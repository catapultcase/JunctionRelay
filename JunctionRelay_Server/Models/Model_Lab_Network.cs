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

namespace JunctionRelayServer.Models
{
    // Homelab module (LAB) — the NETWORK page as data: machines and switches, their ports and the links
    // between them, driven by the Lab inventory (a switch brings its ports with it) and editable in the web
    // UI and over MCP. Three tables, soft references only (no foreign keys - the Lab module stays removable
    // as a unit):
    //   node - a device on the page: a Lab machine, a Lab component (a switch, a modem) or a PLACEHOLDER for
    //          something not bought yet (a label and a typed port list; always planned). Its frame is the Lab
    //          Space it is placed in, unless SpaceId overrides it; X/Y is where it is drawn (frames are drawn
    //          around their devices, so moving a frame moves its devices).
    //   port - one port of a node: name, media (rj45 | sfp | sfp28 | qsfp | other), speed in Gb/s, the card
    //          edge it is drawn on, an optional module fitted in the cage (an inventory part - an SFP+ to RJ45
    //          transceiver) and the component that provides it (the NIC in a machine).
    //   link - port to port, live or planned. Its speed is never stored: it is the slower end.
    //   zone - a walled-off part of the network: dmz (servers exposed to the internet) or untrusted (devices
    //          kept off the LAN - an agents' box, IoT). Drawn as a red hatched outline around its devices; a
    //          device is in at most one zone (Lab_Network_ZoneNodes, keyed by NodeId).
    //   vlan - a VLAN: tag (1-4094), name, colour, subnet, and the device its gateway interface lives on
    //          (pfSense). Membership is per PORT, as on the real switch (Lab_Network_PortVlans): a port is an
    //          access port on one VLAN (untagged) and/or a trunk carrying tagged ones. A link carries a VLAN
    //          when both its ends do; the page traces each VLAN from its gateway along those links.
    // Ports are generated once from a record's `ports` spec field ("4x RJ45 2.5G, 2x SFP+ 10G" on a switch;
    // a machine sums its installed NICs and motherboard) and are ordinary rows afterwards.
    public class Model_Lab_NetworkNode
    {
        public int Id { get; set; }
        public int PlanId { get; set; }                 // 0 = Deployed; see Model_Lab_NetworkPlan
        public int? MachineId { get; set; }             // exactly one of MachineId / ComponentId, or neither for a placeholder
        public int? ComponentId { get; set; }
        public string? Label { get; set; }              // a placeholder's name; otherwise an optional display name ("Big Switch")
        public string? PortsSpec { get; set; }          // a placeholder's port list, same grammar as the spec field
        public string Status { get; set; } = "live";    // live | planned (placeholders are always planned)
        public int? SpaceId { get; set; }               // NULL = the Space the record is placed in; none = outside every frame
        // X/Y: where it is drawn - the card's top-left in canvas pixels, on the page's 20px grid, set by
        // dragging it in Edit layout (or lab_set_network_node x/y). A new device without them is put on a
        // free spot below the map; NULL shows it in the page's "not placed yet" tray.
        public int? X { get; set; }
        public int? Y { get; set; }
        public string? Notes { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        // Read-side, resolved from the Lab - never stored.
        public string? DisplayName { get; set; }        // Label, else the machine name / manufacturer + model
        public string? RefLine { get; set; }            // "machine · Unraid", "component #1216 · TRENDnet TEG-S762", "placeholder"
        public int? ResolvedSpaceId { get; set; }
        public string? ResolvedSpaceName { get; set; }
        public string? PlacementNote { get; set; }      // "U7-U10"
        // The frame it is drawn in: its top-level Space (a room), and inside it the rack or desk it
        // sits in when that is not the room itself. A rack with no room is its own frame with no sub-frame.
        public int? FrameSpaceId { get; set; }
        public string? FrameSpaceName { get; set; }
        public int? SubSpaceId { get; set; }
        public string? SubSpaceName { get; set; }
        // Every Space it sits in, room first: [Den, Den Workbench, RackMate T2]. The page draws a frame per
        // level from this (FrameSpace/SubSpace above are its first and last, kept for older readers).
        public List<int>? SpacePath { get; set; }
        public bool Missing { get; set; }               // the machine/component it points at is gone
    }

    public class Model_Lab_NetworkPort
    {
        public int Id { get; set; }
        public int NodeId { get; set; }
        public string Name { get; set; } = string.Empty;   // "SFP+ 1", "2.5G-3", "LAN"
        public string Media { get; set; } = "rj45";        // rj45 | sfp | sfp28 | qsfp | other
        public double? SpeedGb { get; set; }
        public string Side { get; set; } = "bottom";       // left | right | top | bottom - the card edge it is drawn on
        public int Position { get; set; }                  // order along that edge
        public int? ModuleComponentId { get; set; }        // the part fitted in the cage (an SFP+ to RJ45 transceiver)
        public string? ModuleLabel { get; set; }           // when the module is not in the inventory
        public int? SourceComponentId { get; set; }        // the NIC / motherboard that provides it on a machine
        public string? Notes { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        public string? ModuleName { get; set; }            // read-side
        public string? SourceName { get; set; }
        // read-side, from Lab_Network_PortVlans: set with PUT ports/{id}/vlans or lab_set_network_port
        public int? UntaggedVlanId { get; set; }           // the access (native) VLAN
        public List<int> TaggedVlanIds { get; set; } = new();
    }

    public class Model_Lab_NetworkLink
    {
        public int Id { get; set; }
        public int PortAId { get; set; }
        public int PortBId { get; set; }
        public string Status { get; set; } = "live";       // live | planned
        public string? Notes { get; set; }
        // Edit layout's dragged bend: the line runs straight out of each tab, across to this x (BendX: its
        // vertical run) or this y (BendY: its horizontal run), and along it between them. At most one is set;
        // both null = routed automatically.
        public int? BendX { get; set; }
        public int? BendY { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        public double? SpeedGb { get; set; }               // read-side: the slower end
    }

    public class Model_Lab_NetworkZone
    {
        public int Id { get; set; }
        public int PlanId { get; set; }
        public string Name { get; set; } = string.Empty;   // "Sandbox", "IoT"
        public string Kind { get; set; } = "untrusted";    // dmz | untrusted
        public string? Notes { get; set; }
        public List<int> NodeIds { get; set; } = new();    // its devices; saving a zone replaces the list
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    public class Model_Lab_NetworkVlan
    {
        public int Id { get; set; }
        public int PlanId { get; set; }
        public int Tag { get; set; }                       // 1-4094, unique in its plan
        public string Name { get; set; } = string.Empty;   // "IoT", "Servers"
        public string Color { get; set; } = "#1e88e5";     // #rrggbb, drawn on its links and devices
        public string? Subnet { get; set; }                // "10.0.30.0/24"
        public int? GatewayNodeId { get; set; }            // where its interface lives (pfSense) - the path starts here
        public string? Notes { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    // A port's VLAN membership, as one write: { untaggedVlanId: 3, taggedVlanIds: [1, 2] }.
    public class Model_Lab_NetworkPortVlans
    {
        public int? UntaggedVlanId { get; set; }
        public List<int> TaggedVlanIds { get; set; } = new();
    }

    // A VLAN laid along the link path from a start device (the gateway, or a switch) to end devices: what
    // each port on the way would carry. Tagged on every link between, untagged on the last hop to an end
    // device unless asked tagged. Nothing written unless applied.
    public class Model_Lab_NetworkVlanPath
    {
        public int FromNodeId { get; set; }
        public List<int> ToNodeIds { get; set; } = new();
        public bool Tagged { get; set; }                   // true: the end devices' ports carry it tagged too
        public bool Apply { get; set; }
    }

    public class Model_Lab_NetworkVlanPathResult
    {
        public List<int> NodeIds { get; set; } = new();
        public List<int> LinkIds { get; set; } = new();
        public List<PortChange> Ports { get; set; } = new();
        public List<string> Conflicts { get; set; } = new();   // a port already untagged on another VLAN - nothing is written while any remain
        public string? Error { get; set; }                     // no path: names the gap
        public bool Applied { get; set; }
        public class PortChange
        {
            public int PortId { get; set; }
            public string Mode { get; set; } = "tagged";   // tagged | untagged
            public string Change { get; set; } = "add";    // add | mode (was carried the other way) | none (already so)
            public string Text { get; set; } = "";
        }
    }

    // How far a frame or a zone outline is grown past the box drawn around its devices, per edge, in canvas
    // pixels - set by dragging the edge in Edit layout. Key "space:{SpaceId}" (a room, rack or desk frame) or
    // "zone:{ZoneId}". All zero = no row.
    public class Model_Lab_NetworkMargin
    {
        public string Key { get; set; } = string.Empty;
        public int GrowLeft { get; set; }
        public int GrowTop { get; set; }
        public int GrowRight { get; set; }
        public int GrowBottom { get; set; }
    }

    // One Save of the page's Edit layout: device positions, port edges and frame/zone margins, in one transaction.
    public class Model_Lab_NetworkLayout
    {
        public List<NodeAt> Nodes { get; set; } = new();
        public List<PortAt> Ports { get; set; } = new();
        public List<Model_Lab_NetworkMargin> Margins { get; set; } = new();
        public List<LinkAt> Links { get; set; } = new();
        public class NodeAt { public int Id { get; set; } public int X { get; set; } public int Y { get; set; } }
        public class LinkAt { public int Id { get; set; } public int? BendX { get; set; } public int? BendY { get; set; } }
        public class PortAt { public int Id { get; set; } public string Side { get; set; } = "bottom"; public int Position { get; set; } }
    }

    // A version of the network page other than the Deployed one (PlanId 0, no row). draft: being planned,
    // editable. archived: a Deployed page that a deploy replaced, read-only; deploying it puts it back.
    public class Model_Lab_NetworkPlan
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Status { get; set; } = "draft";      // draft | archived
        public string? Notes { get; set; }
        public DateTime? ArchivedAt { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    // The whole page in one read, plus the checks worked out from it.
    public class Model_Lab_NetworkGraph
    {
        public int PlanId { get; set; }                    // which version this is: 0 = Deployed
        public bool ReadOnly { get; set; }                 // an archived plan
        public List<Model_Lab_NetworkNode> Nodes { get; set; } = new();
        public List<Model_Lab_NetworkPort> Ports { get; set; } = new();
        public List<Model_Lab_NetworkLink> Links { get; set; } = new();
        public List<Model_Lab_NetworkZone> Zones { get; set; } = new();
        public List<Model_Lab_NetworkVlan> Vlans { get; set; } = new();
        public List<Model_Lab_NetworkMargin> Margins { get; set; } = new();
        public List<Model_Lab_NetworkCheck> Checks { get; set; } = new();
        // The Spaces the frames are drawn from: nesting, and a rack's height and width so it is drawn to scale.
        public List<Model_Lab_NetworkSpace> Spaces { get; set; } = new();
        // VLAN gaps (a link carrying a VLAN at one end only, a device cut off from its gateway), each with its fix.
        // Also listed in Checks; lab_network_check adds them to the layout's problems.
        public List<Model_Lab_NetworkProblem> VlanProblems { get; set; } = new();
    }

    public class Model_Lab_NetworkSpace
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Kind { get; set; }                  // Room | Rack | Desk | Shelf | Cabinet
        public int? ParentSpaceId { get; set; }
        public int? HeightU { get; set; }
        public double? WidthInches { get; set; }
    }

    public class Model_Lab_NetworkCheck
    {
        public string Level { get; set; } = "info";        // ok | info | warn
        public string Text { get; set; } = string.Empty;
    }

    // What the layout engine (Service_Lab_Network_Engine) returns: the page's own checks of its layout, and
    // for op "arrange" the changes that clear them. Geometry only when asked for.
    public class Model_Lab_NetworkEngineResult
    {
        public List<Model_Lab_NetworkProblem> Problems { get; set; } = new();
        public EngineRect Bounds { get; set; } = new();
        public List<EngineFrame>? Frames { get; set; }
        public List<EngineCard>? Cards { get; set; }
        public List<EngineZone>? Zones { get; set; }
        public List<EngineRoute>? Routes { get; set; }
        public EngineArrange? Arrange { get; set; }

        public class EngineRect { public double X { get; set; } public double Y { get; set; } public double W { get; set; } public double H { get; set; } }
        public class EngineFrame : EngineRect { public int SpaceId { get; set; } public string Name { get; set; } = ""; public int Depth { get; set; } public int? ParentSpaceId { get; set; } }
        public class EngineCard : EngineRect { public int Id { get; set; } public string Name { get; set; } = ""; }
        public class EngineZone : EngineRect { public int Id { get; set; } public string Name { get; set; } = ""; public int? SpaceId { get; set; } }
        public class EngineRoute { public int Id { get; set; } public List<EnginePoint> Points { get; set; } = new(); }
        public class EnginePoint { public double X { get; set; } public double Y { get; set; } }
        public class EngineArrange
        {
            public Model_Lab_NetworkLayout Patch { get; set; } = new();
            public List<Model_Lab_NetworkProblem> Before { get; set; } = new();
            public List<string> Steps { get; set; } = new();
        }
    }

    public class Model_Lab_NetworkProblem
    {
        public string Kind { get; set; } = "";             // vlan (from the data, not the layout) | overlap | foreign-frame | frame-overlap | zone-outside | over-text | hugs-edge | crossing | racks-unequal | long-title | unrouted
        public string Text { get; set; } = "";
        public string? Fix { get; set; }                   // what would clear it, in MCP tool terms
        public List<int>? NodeIds { get; set; }
        public List<int>? LinkIds { get; set; }
        public List<int>? PortIds { get; set; }
        public List<int>? SpaceIds { get; set; }
    }
}
