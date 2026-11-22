"""
title: JunctionRelay Serving
author: JunctionRelay
author_url: https://github.com/catapultcase/JunctionRelay
version: 0.1.0
license: GPL-3.0-or-later
required_open_webui_version: 0.12.3
description: Lists one model per JunctionRelay serving alias and effort tier, read from the serving contract each time models are listed, and forwards chats to the model server the contract names.
"""

# This file is part of JunctionRelay.
#
# Copyright (C) 2024–present Jonathan Mills, CatapultCase
#
# JunctionRelay is free software: you can redistribute it and/or modify
# it under the terms of the GNU General Public License as published by
# the Free Software Foundation, either version 3 of the License, or
# (at your option) any later version.
#
# JunctionRelay is distributed in the hope that it will be useful,
# but WITHOUT ANY WARRANTY; without even the implied warranty of
# MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
# GNU General Public License for more details.
#
# You should have received a copy of the GNU General Public License
# along with JunctionRelay. If not, see <https://www.gnu.org/licenses/>.

# A manifold Pipe. Nothing is stored: the model list, the names and the address a chat is sent to
# are read from JunctionRelay's serving contract (GET <JR>/api/serving/<alias>), so loading another
# model in JunctionRelay shows here on the next model list and on the next message. There is nothing
# to poke and no database to edit. README.md beside this file has the setup.

import asyncio
import json
import logging
import re
import time

import aiohttp
from pydantic import BaseModel, Field
from starlette.responses import StreamingResponse

log = logging.getLogger("junctionrelay_serving")

REPORT_SECONDS = 600  # repeat the applied report this often while in use, so "last seen" stays true
RETRY_SECONDS = 60  # a failed report (JunctionRelay down, name not registered) waits this long


def _slug(text: str) -> str:
    return re.sub(r"[^a-z0-9]+", "-", text.lower()).strip("-")


def _window(tokens) -> str:
    if not tokens:
        return ""
    return f"{round(tokens / 1048576)}M" if tokens >= 1048576 else f"{round(tokens / 1000)}K"


class Pipe:
    class Valves(BaseModel):
        JR_URL: str = Field(default="", description="JunctionRelay address, e.g. http://junctionrelay.lan:7180")
        JR_KEY: str = Field(
            default="",
            description="JunctionRelay Integration key (Settings → Local MCP → Integration key; sent as a Bearer token). Read-only: it reads what each model server is serving and reports what was applied. Use it, not the Local MCP key.",
            json_schema_extra={"input": {"type": "password"}},
        )
        ALIASES: str = Field(default="", description="Serving aliases to list, comma separated.")
        INTEGRATION_NAME: str = Field(
            default="",
            description="This instance's name under Models > Serving > Integrations. Empty: nothing is reported.",
        )
        TIERS: str = Field(
            default="{}",
            description='Effort tiers as JSON, per alias or "*" for all: {"*": {"Full": "high", "Brief": "low"}}. '
            "One model is listed per alias and tier; the value is sent as reasoning_effort (empty: not sent). "
            "{} lists one model per alias.",
        )
        ENGINE_API_KEY: str = Field(
            default="",
            description="Bearer token for the model servers, when they check one.",
            json_schema_extra={"input": {"type": "password"}},
        )
        SEND_MAX_TOKENS: bool = Field(
            default=False,
            description="Send the contract's maxTokens as max_tokens when the chat sets none. Off: no cap is sent.",
        )
        SYNC_MODEL_ROWS: bool = Field(
            default=True,
            description="When one of these models has its own settings row (Admin > Settings > Models), keep that "
            "row's name and vision switch equal to the contract. Off: a saved row keeps the name it was saved with.",
        )
        CACHE_SECONDS: int = Field(default=15, ge=0, description="How long one contract read is reused.")
        TIMEOUT_SECONDS: int = Field(default=10, ge=1, description="Timeout for JunctionRelay and for connecting.")

    def __init__(self):
        self.type = "manifold"
        self.valves = self.Valves()
        self._contracts = {}  # alias -> (read at, contract or None when the alias is not in the profile)
        self._source = None  # the JR address and key the cache belongs to
        self._reported = {}  # alias -> (contractVersion, reported at)
        self._tasks = set()
        self._function_id = None

    # ---- configuration --------------------------------------------------------------------

    def _aliases(self) -> list[str]:
        return [a.strip() for a in self.valves.ALIASES.split(",") if a.strip()]

    def _tiers(self, alias: str) -> list[tuple[str, str]]:
        """[(label, effort)] for an alias; [("", "")] when no tiers are set."""
        try:
            table = json.loads(self.valves.TIERS or "{}")
            tiers = table.get(alias, table.get("*")) if isinstance(table, dict) else None
        except ValueError as e:
            log.warning("TIERS is not valid JSON (%s); listing one model per alias", e)
            tiers = None
        if not isinstance(tiers, dict) or not tiers:
            return [("", "")]
        return [(str(label), str(effort or "")) for label, effort in tiers.items()]

    @staticmethod
    def _model_id(alias: str, label: str) -> str:
        return f"{alias}-{_slug(label)}" if label else alias

    def _resolve(self, sub_id: str):
        for alias in self._aliases():
            for label, effort in self._tiers(alias):
                if self._model_id(alias, label) == sub_id:
                    return alias, label, effort
        return None

    # ---- the contract ---------------------------------------------------------------------

    def _jr_headers(self) -> dict:
        return {"Authorization": f"Bearer {self.valves.JR_KEY}"}

    async def _contract(self, alias: str):
        """(contract or None, fresh). None: the alias is not in the active profile, or JunctionRelay
        has never answered. An unreachable JunctionRelay keeps the last good contract."""
        source = (self.valves.JR_URL, self.valves.JR_KEY)
        if source != self._source:
            self._contracts, self._reported, self._source = {}, {}, source
        cached = self._contracts.get(alias)
        if cached and time.monotonic() - cached[0] < self.valves.CACHE_SECONDS:
            return cached[1], False
        url = f"{self.valves.JR_URL.rstrip('/')}/api/serving/{alias}"
        try:
            timeout = aiohttp.ClientTimeout(total=self.valves.TIMEOUT_SECONDS)
            async with aiohttp.ClientSession(timeout=timeout) as session:
                async with session.get(url, headers=self._jr_headers()) as r:
                    if r.status == 404:
                        log.info("alias '%s' is not in the active profile: %s", alias, (await r.text())[:200])
                        self._contracts[alias] = (time.monotonic(), None)
                        return None, True
                    r.raise_for_status()
                    contract = await r.json()
        except Exception as e:
            log.warning("JunctionRelay did not answer for '%s' (%s); keeping the last contract", alias, e)
            return (cached[1] if cached else None), False
        self._contracts[alias] = (time.monotonic(), contract)
        return contract, True

    def _report(self, alias: str, contract: dict):
        """Tell JunctionRelay which contract version is in use here. Nothing is stored, so the version
        just read IS the one applied. Sent when it changes, and again every REPORT_SECONDS of use."""
        name, version = self.valves.INTEGRATION_NAME.strip(), contract.get("contractVersion")
        if not name or not version:
            return
        last = self._reported.get(alias)
        if last and last[0] == version and time.monotonic() - last[1] < REPORT_SECONDS:
            return
        self._reported[alias] = (version, time.monotonic())

        async def send():
            url = f"{self.valves.JR_URL.rstrip('/')}/api/serving/{alias}/applied"
            # "client" is the same field's name before Integrations; an older JunctionRelay reads only that.
            body = {"integration": name, "client": name, "contractVersion": version}
            try:
                timeout = aiohttp.ClientTimeout(total=self.valves.TIMEOUT_SECONDS)
                async with aiohttp.ClientSession(timeout=timeout) as session:
                    async with session.post(url, json=body, headers=self._jr_headers()) as r:
                        if r.status >= 400:
                            raise RuntimeError(f"HTTP {r.status}: {(await r.text())[:200]}")
                log.info("reported %s %s as %s", alias, version, name)
            except Exception as e:
                self._reported[alias] = (version, time.monotonic() - REPORT_SECONDS + RETRY_SECONDS)
                log.warning("applied report for '%s' failed: %s", alias, e)

        task = asyncio.create_task(send())
        self._tasks.add(task)
        task.add_done_callback(self._tasks.discard)

    # ---- the model list -------------------------------------------------------------------

    @staticmethod
    def _name(alias: str, label: str, c: dict) -> str:
        # The tier sits right after the server's name: the picker cuts long names off at the end.
        head = (c.get("display") or alias) + (f" ({label})" if label else "")
        if not c.get("model"):
            return f"{head} | nothing loaded"
        streams = f"{c['slots']} streams" if c.get("slots") else ""
        if streams and c.get("sharedWith"):
            streams += f" shared with {', '.join(c['sharedWith'])}"
        facts = [c["model"], c.get("quant"), _window(c.get("contextTokens")), streams, "vision" if c.get("vision") else ""]
        return f"{head} | " + " · ".join(f for f in facts if f)

    async def pipes(self) -> list[dict]:
        if not self.valves.JR_URL or not self._aliases():
            return [{"id": "setup", "name": "JunctionRelay Serving: set JR_URL, JR_KEY and ALIASES in the Valves"}]
        aliases = self._aliases()
        contracts = await asyncio.gather(*(self._contract(a) for a in aliases))
        models, fresh = [], []
        for alias, (contract, is_fresh) in zip(aliases, contracts):
            if contract is None:
                continue
            self._report(alias, contract)
            for label, _ in self._tiers(alias):
                model = {"id": self._model_id(alias, label), "name": self._name(alias, label, contract)}
                models.append(model)
                if is_fresh:
                    fresh.append((model, bool(contract.get("vision"))))
        if fresh and self.valves.SYNC_MODEL_ROWS:
            await self._sync_rows(fresh)
        return models

    def _own_id(self):
        """This function's id in Open WebUI. Learned from a chat (the model id carries it); before the
        first chat, from the module name the loader gives a function: function_<id>[_<hex>]."""
        if self._function_id:
            return self._function_id
        m = re.fullmatch(r"function_(.+?)(?:_[0-9a-f]{32})?", __name__)
        return m.group(1) if m else None

    async def _sync_rows(self, fresh):
        """A model with a settings row shows the ROW's name, so a saved row would freeze the name.
        Keep such rows (never workspace models built on top, never a row that does not exist) equal
        to the contract, through Open WebUI's own model store."""
        function_id = self._own_id()
        if not function_id:
            return
        try:
            from open_webui.models.models import ModelForm, Models

            for model, vision in fresh:
                full_id = f"{function_id}.{model['id']}"
                row = await Models.get_model_by_id(full_id)
                if not row or row.base_model_id:
                    continue
                meta = row.meta.model_dump()
                capabilities = dict(meta.get("capabilities") or {})
                if row.name == model["name"] and capabilities.get("vision", True) == vision:
                    continue
                capabilities["vision"] = vision
                meta["capabilities"] = capabilities
                await Models.update_model_by_id(
                    full_id,
                    ModelForm(
                        id=full_id,
                        name=model["name"],
                        meta=meta,
                        params=row.params.model_dump(),
                        commit_message="JunctionRelay serving contract",
                    ),
                )
                log.info("settings row %s now reads '%s'", full_id, model["name"])
        except Exception as e:
            log.warning("could not true up the settings rows: %s", e)

    # ---- a chat ---------------------------------------------------------------------------

    async def pipe(self, body: dict):
        function_id, _, sub_id = body.get("model", "").partition(".")
        self._function_id = function_id or self._function_id
        resolved = self._resolve(sub_id)
        if not resolved:
            raise Exception(f"'{sub_id}' is not one of this function's models; check ALIASES and TIERS")
        alias, _, effort = resolved
        contract, _ = await self._contract(alias)
        if not contract or not contract.get("baseUrl"):
            raise Exception(f"JunctionRelay has no model server for '{alias}' in the active profile")
        self._report(alias, contract)

        payload = {**body, "model": contract.get("servedId") or alias}
        # The tier is the default; an effort set on the chat or on the model's settings row wins.
        if effort and not payload.get("reasoning_effort"):
            payload["reasoning_effort"] = effort
        if self.valves.SEND_MAX_TOKENS and contract.get("maxTokens"):
            if not payload.get("max_tokens") and not payload.get("max_completion_tokens"):
                payload["max_tokens"] = contract["maxTokens"]
        if payload.get("stream"):
            # Token counts come only when asked for.
            payload["stream_options"] = {**(payload.get("stream_options") or {}), "include_usage": True}

        headers = {"Content-Type": "application/json"}
        if self.valves.ENGINE_API_KEY:
            headers["Authorization"] = f"Bearer {self.valves.ENGINE_API_KEY}"
        url = f"{contract['baseUrl'].rstrip('/')}/chat/completions"
        timeout = aiohttp.ClientTimeout(total=None, sock_connect=self.valves.TIMEOUT_SECONDS)
        session = aiohttp.ClientSession(timeout=timeout)
        try:
            response = await session.post(url, json=payload, headers=headers)
            if response.status >= 400:
                raise Exception(f"{alias} answered HTTP {response.status}: {(await response.text())[:500]}")
            if not payload.get("stream"):
                answer = await response.json()
                await session.close()
                return answer
        except BaseException:
            await session.close()
            raise
        return StreamingResponse(self._relay(session, response), media_type="text/event-stream")

    @staticmethod
    async def _relay(session, response):
        """The engine's event stream, one line at a time and otherwise untouched: text, reasoning,
        tool calls and usage reach Open WebUI exactly as a direct connection would deliver them."""
        try:
            buffer = b""
            async for chunk in response.content.iter_any():
                buffer += chunk
                *lines, buffer = buffer.split(b"\n")
                for line in lines:
                    if line.strip():
                        yield line.strip() + b"\n\n"
            if buffer.strip():
                yield buffer.strip() + b"\n\n"
        finally:
            response.close()
            await session.close()
