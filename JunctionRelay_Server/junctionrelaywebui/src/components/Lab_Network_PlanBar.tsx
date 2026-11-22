/*
 * This file is part of JunctionRelay.
 *
 * Copyright (C) 2024–present Jonathan Mills, CatapultCase
 *
 * JunctionRelay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * JunctionRelay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with JunctionRelay. If not, see <https://www.gnu.org/licenses/>.
 */
import { useState } from "react";
import {
    Box, Button, Chip, Dialog, DialogActions, DialogContent, DialogTitle, MenuItem, Tab, Tabs, TextField, Typography,
} from "@mui/material";
import AddIcon from "@mui/icons-material/Add";
import { NetPlan } from "./Lab_Network_Model";
import { putJson } from "./Lab_Network_Dialogs";
import { errorMessage } from "../utils/errors";

// The Network page's tabs: Deployed (what is built), then each plan - a copy of a version of the page, edited
// apart from it. Deploy makes a plan the Deployed page; the page it replaces is kept as an archived plan
// (read-only, greyed), and deploying that one is the undo.

interface Props {
    plans: NetPlan[];
    planId: number;
    onSelect: (id: number) => void;
    onChanged: (select?: number) => Promise<void>;
}

type Ask = { kind: "new" } | { kind: "rename"; plan: NetPlan } | { kind: "delete"; plan: NetPlan } | { kind: "deploy"; plan: NetPlan };

const LabNetworkPlanBar = ({ plans, planId, onSelect, onChanged }: Props) => {
    const [ask, setAsk] = useState<Ask | null>(null);
    const [name, setName] = useState("");
    const [from, setFrom] = useState(0);
    const [busy, setBusy] = useState(false);
    const [problem, setProblem] = useState<string | null>(null);
    const current = plans.find(p => p.id === planId);
    const open = (a: Ask) => {
        setAsk(a); setProblem(null);
        setName(a.kind === "rename" ? a.plan.name : "");
        setFrom(planId);
    };
    const run = async () => {
        if (!ask) return;
        setBusy(true); setProblem(null);
        try {
            let select: number | undefined;
            if (ask.kind === "new") {
                const res = await putJson("/api/lab/network/plans", "POST", { name, fromPlan: from });
                if (!res.ok) throw new Error(await res.text());
                select = ((await res.json()) as { id: number }).id;
            } else if (ask.kind === "rename") {
                const res = await putJson(`/api/lab/network/plans/${ask.plan.id}`, "PUT", { name });
                if (!res.ok) throw new Error(await res.text());
            } else if (ask.kind === "delete") {
                const res = await putJson(`/api/lab/network/plans/${ask.plan.id}`, "DELETE");
                if (!res.ok) throw new Error(await res.text());
                select = 0;
            } else {
                const res = await putJson(`/api/lab/network/plans/${ask.plan.id}/deploy`, "POST");
                if (!res.ok) throw new Error(await res.text());
                select = 0;
            }
            await onChanged(select);
            setAsk(null);
        } catch (e) { setProblem(errorMessage(e)); } finally { setBusy(false); }
    };

    return (
        <Box sx={{ display: "flex", alignItems: "center", gap: 1, borderBottom: 1, borderColor: "divider", mb: 2, flexWrap: "wrap" }}>
            <Tabs value={planId} onChange={(_, v: number) => onSelect(v)} variant="scrollable" scrollButtons="auto" sx={{ minHeight: 40, flex: "0 1 auto" }}>
                <Tab value={0} label="Deployed" sx={{ minHeight: 40, fontWeight: 700 }} />
                {plans.map(p => (
                    <Tab key={p.id} value={p.id} label={p.name} title={p.status === "archived" ? "A Deployed page a deploy replaced - read-only" : "A plan"}
                        sx={{ minHeight: 40, fontStyle: p.status === "archived" ? "italic" : undefined, color: p.status === "archived" ? "text.disabled" : undefined }} />
                ))}
            </Tabs>
            <Button size="small" startIcon={<AddIcon />} onClick={() => open({ kind: "new" })}>New plan</Button>
            <Box sx={{ flex: 1 }} />
            {current && (
                <Box sx={{ display: "flex", alignItems: "center", gap: 1 }}>
                    {current.status === "archived" && <Chip size="small" label="Archived · read-only" />}
                    <Button size="small" variant="contained" color="warning" onClick={() => open({ kind: "deploy", plan: current })}
                        title="Make this the Deployed page - when the physical work is done">Deploy</Button>
                    {current.status !== "archived" && <Button size="small" onClick={() => open({ kind: "rename", plan: current })}>Rename</Button>}
                    <Button size="small" color="error" onClick={() => open({ kind: "delete", plan: current })}>Delete</Button>
                </Box>
            )}

            <Dialog open={ask !== null} onClose={() => !busy && setAsk(null)} maxWidth="xs" fullWidth>
                <DialogTitle>
                    {ask?.kind === "new" ? "New plan" : ask?.kind === "rename" ? "Rename plan" : ask?.kind === "delete" ? `Delete ${ask.plan.name}?` : ask ? `Deploy ${ask.plan.name}?` : ""}
                </DialogTitle>
                <DialogContent>
                    {(ask?.kind === "new" || ask?.kind === "rename") && (
                        <TextField autoFocus fullWidth size="small" label="Name" value={name} onChange={e => setName(e.target.value)} sx={{ mt: 1 }}
                            onKeyDown={e => { if (e.key === "Enter" && name.trim()) run(); }} />
                    )}
                    {ask?.kind === "new" && (
                        <TextField select fullWidth size="small" label="Copy of" value={from} onChange={e => setFrom(Number(e.target.value))} sx={{ mt: 2 }}>
                            <MenuItem value={0}>Deployed</MenuItem>
                            {plans.map(p => <MenuItem key={p.id} value={p.id}>{p.name}</MenuItem>)}
                        </TextField>
                    )}
                    {ask?.kind === "delete" && (
                        <Typography sx={{ fontSize: 14 }}>Its devices, links, zones, VLANs and layout go with it. Deployed and the Lab records are not touched.</Typography>
                    )}
                    {ask?.kind === "deploy" && (
                        <Typography sx={{ fontSize: 14 }}>
                            {ask.plan.name} becomes the Deployed page. The page it replaces is kept as an archived plan, read-only; deploy that one to undo.
                            Deploy once the physical work is done.
                        </Typography>
                    )}
                    {problem && <Typography sx={{ mt: 1.5, fontSize: 13, color: "error.main" }}>{problem}</Typography>}
                </DialogContent>
                <DialogActions>
                    <Button onClick={() => setAsk(null)} disabled={busy}>Cancel</Button>
                    <Button variant="contained" onClick={run} color={ask?.kind === "delete" ? "error" : ask?.kind === "deploy" ? "warning" : "primary"}
                        disabled={busy || ((ask?.kind === "new" || ask?.kind === "rename") && !name.trim())}>
                        {ask?.kind === "new" ? "Create" : ask?.kind === "rename" ? "Rename" : ask?.kind === "delete" ? "Delete" : "Deploy"}
                    </Button>
                </DialogActions>
            </Dialog>
        </Box>
    );
};

export default LabNetworkPlanBar;
