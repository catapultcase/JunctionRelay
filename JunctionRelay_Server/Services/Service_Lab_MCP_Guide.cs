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

namespace JunctionRelayServer.Services
{
    // How the Lab and Models pages are populated: the joins between tools that no single
    // tool's description can carry. Sent as the MCP server's instructions and returned by
    // lab_guide, so a client that drops server instructions can still read it.
    public static class Service_Lab_MCP_Guide
    {
        public const string Text = @"JunctionRelay Lab + Models: how the pages are populated

ORDER OF OPERATIONS
Lab (hardware):
1. Machines (lab_add_machine). Check lab_briefing first: a duplicate splits parts, serving and benchmarks.
2. Parts into them (lab_add_from_invoice, lab_move_component). NICs and motherboards carry a 'ports' spec
   ('4x RJ45 2.5G, 2x SFP+ 10G'); the network page reads ports from it.
3. Spaces (lab_add_space, lab_place_in_space): racks and rooms; a network device's frame is its Space.
   Spaces nest (a rack on a desk in a room) and the page draws a frame per level; give racks their U height
   and width so they are drawn to scale.
4. Network (lab_set_network_node, then lab_set_network_port / lab_connect, lab_set_network_zone).
   Then lab_network_check: it sees the page as drawn (no browser needed) and names each problem with its fix.
   lab_network_arrange tidies it - a dry run first, apply=true to save. lab_set_frame sizes a frame.
   VLANs after the links: lab_set_vlan (tag, name, color, subnet, gateway = the pfSense node), then
   lab_vlan_path vlan= to= (from= defaults to the gateway) lays it along the links - tagged between switches,
   untagged on the last hop to each end device; a dry run first, apply=true to save. Membership is per port
   (lab_set_network_port untaggedVlan / addTagged for one-offs). lab_vlans vlan= prints the traced path;
   lab_network_check lists the gaps ([vlan]) with their fixes.
5. Machine groups (lab_set_machine_group) match a machine FIELD (role by default), not a list of names.
Models (software):
1. Catalog entry per checkpoint: models_refresh_storage creates it from its folder and DERIVES its quant list
   (quant, size, MTP read from the files) and fills blank params, release, architecture, context and
   category from Hugging Face; models_update_model curates the rest (family, active params, an LLM's
   category, notes) - models_storage lists the entries still blank. Weights gone = entry gone: a full
   refresh deletes an entry with no folder left (models_delete_model does it now); benchmarks survive.
2. Model servers (models_set_serving_target; the tool names still say 'target'): anything that serves
   one endpoint - one machine, or a head plus N workers - with its own alias, a driver kind and a
   control block. Kind 'agent' drives the box through its model server agent over HTTP with that
   server's own key (generated in the page, never in the block); 'tp-cluster' (SSH) is deprecated.
   JR never logs in to another machine. What a server serves is its serving row, written by a LOAD
   (models_serve preset=...); one row per machine, carrying the server's alias. A PRESET is a model setup a server
   can load (models_catalog lists them).
3. Profiles (models_serving_profiles, models_set_serving_profile): a saved choice of model servers that
   run together, plus which alias reaches which server. Exactly one is active and every alias resolves
   through it; a server outside it cannot be loaded. models_activate_serving_profile switches - a dry
   run (the plan: what stops, what starts) first, apply=true to do it. A profile is NOT a preset.
4. Integrations (models_set_integration): the apps that bind to aliases (OpenCode, Open WebUI, an
   agent). JR publishes the contract (models_contract); apps pull it on their own timer, and one with
   a webhook is also poked (models_poke, over HTTP with the Integration key - never SSH). JR never
   writes an app's files, and each app reports the contract version it applied.
5. Benchmarks (models_record_benchmark, or a suite following the benchmark contract).

NAMING
- A machine's NAME is its role ('Spark A', 'Rig'), the name that survives a hardware swap. The box's own
  manufacturer + model goes in a benchmark row's 'hardware' ('Acer Veriton GN100'). Labels read
  'Spark A (Acer Veriton GN100)'; a pair 'Sparks A+B (... + ...)'. Naming a machine after its tin
  prints the tin twice.
- Hostname is what the box reports; it names the tin and dies with it.

PAIRS AND CLUSTERS (several machines serving one model)
- The serving row and every benchmark row go on the HEAD machine (the one that serves the API).
- The benchmark row's 'hardware' names every tin joined by ' + ' ('Acer Veriton GN100 + Gigabyte AI TOP ATOM');
  each tin is matched to its machine through the Lab parts, which is how the pair label is built.
- A model server names its head machine and its workers ('workerMachines', any number).

HOW A SERVING CARD GETS ITS FIGURES
Prefill, decode and TTFT on a card are LOOKED UP, never typed: the newest benchmark row at the 4k
scenario whose machine, model, quant, contextTokens, kvPrecision and mtp all equal the serving row's.
One field off (quant spelled differently, mtp true on one side only) and the card says 'not measured'.
- mtp = ANY speculative decoding: an MTP head or a separate draft model (DFlash, EAGLE). Set it the same
  way on the serving row and the benchmark rows.
- quant: JR assigns it from the archive folder sourceRepo names (one quant, or the GGUF tier the suite read
  off the loaded file). Labels: a GGUF tier as the file names it ('UD-Q4_K_XL'); a safetensors quant from its
  config plus its publisher unless that is the model's own org ('NVFP4-nvidia', 'MLX-4bit-Vontra', DeepSeek's 'FP8').
- weights GB: a run that does not measure it shows the catalog's size for its quant.
- sourceRepo = the Hugging Face repo of the loaded weights (HF cache path or the folder's .hf-repo). JR resolves it
  to the model's Hugging Face id and links the row by that, the durable key; modelName is only the fallback.

ENGINE
Post engineName ('TensorFold') and engineVersion ('0.6.1') on serving and benchmark rows; the pages show
those two and never parse. engine keeps the full build string (image, patch hash) for the tooltip; a row
with only engine shows it verbatim.";
    }
}
