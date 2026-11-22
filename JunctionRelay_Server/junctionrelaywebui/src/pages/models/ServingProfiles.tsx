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
import { useCallback, useEffect, useRef, useState } from "react";
import {
    Alert, Box, Button, Checkbox, Chip, CircularProgress, Dialog,
    DialogActions, DialogContent, DialogTitle, Divider, IconButton, TextField, Tooltip, Typography,
} from "@mui/material";
import AddIcon from "@mui/icons-material/Add";
import DeleteIcon from "@mui/icons-material/Delete";
import EditIcon from "@mui/icons-material/Edit";
import LayersIcon from "@mui/icons-material/Layers";
import PlayArrowIcon from "@mui/icons-material/PlayArrow";
import PlayCircleOutlineIcon from "@mui/icons-material/PlayCircleOutline";
import StopCircleOutlinedIcon from "@mui/icons-material/StopCircleOutlined";
import { type ColumnDefinition } from "@junctionrelay/styles";
import { errorMessage } from "../../utils/errors";
import {
    ModelServer, PROFILE_JOB_ACTIVE, ProfileJob, ProfilePlan, ServingProfile,
    phaseColor, serverLabel, servingApi,
} from "./servingTypes";
import {
    AliasChip, ColumnPicker, ConfirmDialog, DataTable, InfoTip, Section, TableControls, useServingTable, useViewMode,
} from "./ServingShared";

// PROFILES: which model servers run together, and which alias reaches which server. Exactly one
// is active. Activating another is one job on the server - stop what leaves, LOAD what arrives
// with its last-good preset, poke every integration - and it is confirmed against the server's
// own PLAN (a dry run), so the dialog names what it ends before anything is touched.
//
// The section is a slim bar - its header names the active profile and what it maps - that opens
// to the list. Closed by default, so a one-profile house sees one line.

const COLUMNS: ColumnDefinition<string>[] = [
    { field: "name", label: "Name", sortable: true, alwaysVisible: true },
    { field: "status", label: "Active", sortable: true },
    { field: "servers", label: "Model servers", sortable: true },
    { field: "aliases", label: "Alias → model server", sortable: true },
    { field: "description", label: "Description", sortable: true },
    { field: "actions", label: "Actions", align: "right", pinned: "end", alwaysVisible: true, width: 200 },
];

const EXPANDED_KEY = "models_serving_profiles_expanded";

// Survives a page reload, so an activation in flight is still shown when the page comes back.
const JOB_KEY = "jr.serving.profileJob";

interface MemberForm { on: boolean; aliases: string }
interface ProfileForm { id: number; name: string; description: string; isActive: boolean; members: Record<number, MemberForm> }

interface Props {
    profiles: ServingProfile[];
    servers: ModelServer[];
    // The profiles, the cards and the integrations all moved: read them again.
    onChanged: () => void;
}

const JobSteps = ({ job }: { job: ProfileJob }) => (
    <Box>
        <Box sx={{ display: "flex", alignItems: "center", gap: 1, mb: 1 }}>
            <Chip size="small" color={phaseColor(job.phase)} label={job.phase} />
            <Typography variant="body2" color="text.secondary">
                Job #{job.id}
                {job.finishedAt ? ` · ended ${new Date(job.finishedAt).toLocaleString()}` : ""}
            </Typography>
        </Box>
        {job.note && (
            <Typography variant="body2" color={job.phase === "failed" ? "error" : "text.secondary"} sx={{ mb: 1 }}>
                {job.note}
            </Typography>
        )}
        {(job.steps ?? []).map((s, i) => (
            <Box key={i} sx={{ display: "flex", alignItems: "center", gap: 1, py: 0.25 }}>
                <Chip size="small" variant="outlined" color={phaseColor(s.phase)} label={s.phase} sx={{ minWidth: 72 }} />
                <Typography variant="body2">
                    <strong>{s.action}</strong> {s.alias}{s.preset ? ` · ${s.preset}` : ""}
                    {s.note && <Box component="span" sx={{ color: s.phase === "failed" ? "error.main" : "text.secondary" }}> · {s.note}</Box>}
                </Typography>
            </Box>
        ))}
    </Box>
);

const ServingProfiles = ({ profiles, servers, onChanged }: Props) => {
    const [viewMode, setViewMode] = useViewMode("models_serving_profiles_view_mode");
    const table = useServingTable("models_serving_profiles", COLUMNS, { orderBy: "name", order: "asc" });
    const [deleting, setDeleting] = useState<ServingProfile | null>(null);
    const [error, setError] = useState<string | null>(null);

    const [form, setForm] = useState<ProfileForm | null>(null);
    const [formError, setFormError] = useState<string | null>(null);
    const [saving, setSaving] = useState(false);

    // The activation dialog: the profile asked for, then its plan, then (once confirmed) the job.
    const [asking, setAsking] = useState<ServingProfile | null>(null);
    const [plan, setPlan] = useState<ProfilePlan | null>(null);
    const [planError, setPlanError] = useState<string | null>(null);
    const [starting, setStarting] = useState(false);
    const [job, setJob] = useState<ProfileJob | null>(null);
    // true once this dialog started the job it now shows.
    const [following, setFollowing] = useState(false);

    const serverById = new Map(servers.map(s => [s.id, s]));
    const jobActive = job != null && PROFILE_JOB_ACTIVE.has(job.phase);
    const jobProfile = job ? profiles.find(p => p.id === job.profileId) : undefined;

    const readJob = useCallback(async (id: number) => {
        const j = await servingApi<ProfileJob>(`profile-jobs/${id}`);
        setJob(j);
        return j;
    }, []);

    // An activation started before a reload: pick it up again.
    useEffect(() => {
        let stored = 0;
        try { stored = Number(window.sessionStorage.getItem(JOB_KEY)) || 0; } catch { /* no storage */ }
        if (stored > 0) readJob(stored).catch(() => { /* the job is gone; nothing to show */ });
    }, [readJob]);

    // Each phase moves the cards (a server stopped, the profile switched, a server loading), so
    // the page is read again with it.
    const lastPhase = useRef<string | null>(null);
    useEffect(() => {
        if (!job) return;
        if (lastPhase.current !== job.phase) {
            lastPhase.current = job.phase;
            onChanged();
        }
        if (!PROFILE_JOB_ACTIVE.has(job.phase)) {
            try { window.sessionStorage.removeItem(JOB_KEY); } catch { /* no storage */ }
        }
        // eslint-disable-next-line react-hooks/exhaustive-deps
    }, [job]);

    // Poll while the job runs. A read that fails is shown and tried again on the next tick.
    const jobId = job?.id ?? 0;
    useEffect(() => {
        if (!jobId || !jobActive) return;
        const id = window.setInterval(() => {
            readJob(jobId).then(() => setError(null)).catch(e => setError(errorMessage(e)));
        }, 3000);
        return () => window.clearInterval(id);
    }, [jobId, jobActive, readJob]);

    const askActivate = async (p: ServingProfile) => {
        setAsking(p);
        setPlan(null);
        setPlanError(null);
        setFollowing(false);
        try {
            setPlan(await servingApi<ProfilePlan>(`profiles/${p.id}/plan`));
        } catch (e) {
            setPlanError(errorMessage(e));
        }
    };

    const activate = async () => {
        if (!asking) return;
        setStarting(true);
        try {
            const { jobId } = await servingApi<{ jobId: number }>(`profiles/${asking.id}/activate`, {});
            try { window.sessionStorage.setItem(JOB_KEY, String(jobId)); } catch { /* no storage */ }
            lastPhase.current = null;
            setPlanError(null);
            await readJob(jobId);
            setFollowing(true);
        } catch (e) {
            setPlanError(errorMessage(e));
        } finally {
            setStarting(false);
        }
    };

    const closeAsking = () => { setAsking(null); setPlan(null); setPlanError(null); setFollowing(false); };

    const openForm = (p: ServingProfile | null) => {
        const members: Record<number, MemberForm> = {};
        for (const s of servers) {
            const m = p?.members.find(x => x.targetId === s.id);
            members[s.id] = { on: m != null, aliases: (m?.aliases?.length ? m.aliases : [s.alias]).join(", ") };
        }
        setForm({ id: p?.id ?? 0, name: p?.name ?? "", description: p?.description ?? "", isActive: p?.isActive ?? false, members });
        setFormError(null);
    };

    const setMember = (id: number, patch: Partial<MemberForm>) =>
        setForm(f => f && ({ ...f, members: { ...f.members, [id]: { ...f.members[id], ...patch } } }));

    const save = async () => {
        if (!form) return;
        setSaving(true);
        try {
            const members = servers.filter(s => form.members[s.id]?.on).map(s => {
                const aliases = form.members[s.id].aliases.split(",").map(a => a.trim()).filter(Boolean);
                return { targetId: s.id, aliases: aliases.length ? aliases : [s.alias] };
            });
            await servingApi<ServingProfile>("profiles", {
                body: { id: form.id || undefined, name: form.name.trim(), description: form.description.trim() || null, isActive: form.isActive, members },
            });
            setForm(null);
            onChanged();
        } catch (e) {
            setFormError(errorMessage(e));
        } finally {
            setSaving(false);
        }
    };

    const remove = async (p: ServingProfile) => {
        setDeleting(null);
        try {
            await servingApi(`profiles/${p.id}`, { method: "DELETE" });
            setError(null);
            onChanged();
        } catch (e) {
            setError(errorMessage(e));
        }
    };

    const memberName = (targetId: number) => {
        const s = serverById.get(targetId);
        return s ? (s.displayName ?? s.alias) : `server #${targetId}`;
    };
    const memberAliases = (m: ServingProfile["members"][number]) => {
        const s = serverById.get(m.targetId);
        return m.aliases?.length ? m.aliases : (s ? [s.alias] : []);
    };

    const serverNames = (p: ServingProfile) => p.members.map(m => memberName(m.targetId));
    const aliasNames = (p: ServingProfile) => p.members.flatMap(memberAliases);
    const active = profiles.find(p => p.isActive);

    const sortValue = (p: ServingProfile, field: string): string | number => {
        switch (field) {
            case "description": return p.description ?? "";
            case "status": return p.isActive ? 0 : 1;
            case "servers": return serverNames(p).join(", ");
            case "aliases": return aliasNames(p).join(", ");
            default: return p.name;
        }
    };

    const renderCell = (p: ServingProfile, field: string) => {
        switch (field) {
            case "name": return <Typography fontWeight="medium">{p.name}</Typography>;
            case "description": return p.description || "-";
            case "status": return p.isActive ? <Chip size="small" color="success" label="Active" /> : "-";
            case "servers": return p.members.length === 0 ? "-" : (
                <Box sx={{ display: "flex", gap: 0.5, flexWrap: "wrap" }}>
                    {p.members.map(m => <Chip key={m.targetId} size="small" label={memberName(m.targetId)} />)}
                </Box>
            );
            case "aliases": return p.members.length === 0 ? "-" : (
                <Box sx={{ display: "flex", gap: 0.5, flexWrap: "wrap" }}>
                    {p.members.flatMap(m => memberAliases(m).map(a => (
                        <Chip key={`${m.targetId}:${a}`} size="small" variant="outlined" color="primary"
                            label={`${a} → ${memberName(m.targetId)}`} />
                    )))}
                </Box>
            );
            case "actions": return (
                <Box sx={{ display: "flex", justifyContent: "flex-end", alignItems: "center", gap: 0.5 }}>
                    {!p.isActive && (
                        <Button size="small" variant="outlined" startIcon={<PlayArrowIcon />} disabled={jobActive}
                            onClick={() => askActivate(p)} sx={{ mr: 0.5 }}>
                            Activate
                        </Button>
                    )}
                    <Tooltip title="Edit">
                        <IconButton size="small" onClick={() => openForm(p)}><EditIcon fontSize="small" /></IconButton>
                    </Tooltip>
                    <Tooltip title={p.isActive ? "The active profile cannot be deleted; activate another first" : "Delete"}>
                        <span>
                            <IconButton size="small" disabled={p.isActive} onClick={() => setDeleting(p)}>
                                <DeleteIcon fontSize="small" />
                            </IconButton>
                        </span>
                    </Tooltip>
                </Box>
            );
            default: return "-";
        }
    };

    // What the confirm ends, in words: every server that stops and what it serves right now.
    const ends = (plan?.stopping ?? []).map(s => `${s.displayName ?? s.alias}${s.serving ? ` (${s.serving})` : ""}`);

    return (
        <>
            {/* An activation in flight keeps the bar open: its steps are the thing to watch. */}
            <Section storageKey={EXPANDED_KEY} defaultExpanded={false} forceOpen={jobActive} viewMode={viewMode}
                icon={<LayersIcon color="primary" />}
                title="Profiles"
                chips={<>
                    {active && <Chip size="small" color="success" label={`Active: ${active.name}`} />}
                    {active && (
                        <Chip size="small" label={`${active.members.length} model server${active.members.length === 1 ? "" : "s"}`}
                            sx={{ display: { xs: "none", sm: "inline-flex" } }} />
                    )}
                    <InfoTip title="A profile is a saved choice of model servers and the aliases that reach them. Exactly one is active, and the Serving tab shows its servers. Activating another stops the servers that leave, loads the ones that arrive with their last-good preset, then pokes every integration." />
                </>}
                controls={<>
                    {jobActive && (
                        <Chip size="small" variant="outlined" color="warning" label="Activating"
                            icon={<CircularProgress size={12} color="inherit" />} />
                    )}
                    {profiles.length > 1 && (
                        <Chip size="small" variant="outlined" color="info" label={`${profiles.length} profiles`} />
                    )}
                    <Button size="small" variant="contained" startIcon={<AddIcon />} onClick={() => openForm(null)}>
                        Add profile
                    </Button>
                    <TableControls table={table} viewMode={viewMode} onViewMode={setViewMode} />
                </>}>
                {error && <Alert severity="error" sx={{ m: 2 }} onClose={() => setError(null)}>{error}</Alert>}

                <DataTable table={table} rows={profiles} rowKey={p => p.id} renderCell={renderCell} sortValue={sortValue}
                    emptyText="No profiles found" viewMode={viewMode} />

                {job && !asking && (
                    <Box sx={{ p: 2 }}>
                        <Typography variant="subtitle2" sx={{ mb: 1 }}>
                            {jobActive ? "Activating" : "Last activation:"} {jobProfile?.name ?? `profile #${job.profileId}`}
                        </Typography>
                        <JobSteps job={job} />
                    </Box>
                )}
            </Section>

            <ColumnPicker table={table} />

            <ConfirmDialog open={deleting !== null} color="error" confirmLabel="Delete"
                title={`Delete the profile ${deleting?.name ?? ""}?`}
                onCancel={() => setDeleting(null)} onConfirm={() => deleting && remove(deleting)}>
                <Typography variant="body2">Its model servers stay in the catalog.</Typography>
            </ConfirmDialog>

            {/* Activate: the plan IS the confirm. Once confirmed the same dialog follows the job. */}
            <Dialog open={asking !== null} onClose={closeAsking} maxWidth="sm" fullWidth>
                <DialogTitle>
                    {following
                        ? `Activating ${asking?.name ?? ""}` : `Activate ${asking?.name ?? ""}?`}
                </DialogTitle>
                <DialogContent>
                    {planError && <Alert severity="error" sx={{ mb: 2 }}>{planError}</Alert>}
                    {following && job ? (
                        <JobSteps job={job} />
                    ) : plan == null ? (
                        !planError && (
                            <Box sx={{ display: "flex", alignItems: "center", gap: 1 }}>
                                <CircularProgress size={16} />
                                <Typography variant="body2" color="text.secondary">Reading the plan...</Typography>
                            </Box>
                        )
                    ) : (
                        <Box sx={{ display: "flex", flexDirection: "column", gap: 2 }}>
                            {(plan.warnings ?? []).map((w, i) => <Alert key={i} severity="warning">{w}</Alert>)}

                            <Box>
                                <Box sx={{ display: "flex", alignItems: "center", gap: 1, mb: 0.5 }}>
                                    <StopCircleOutlinedIcon fontSize="small" color="warning" />
                                    <Typography variant="subtitle2">Stops</Typography>
                                    <Chip size="small" label={plan.stopping.length} />
                                </Box>
                                {plan.stopping.length === 0 ? (
                                    <Typography variant="body2" color="text.secondary">Nothing is stopped.</Typography>
                                ) : plan.stopping.map(s => (
                                    <Typography key={s.targetId} variant="body2" sx={{ py: 0.25 }}>
                                        <strong>{serverLabel(s)}</strong>
                                        {s.serving ? <> - serving <strong>{s.serving}</strong> now</> : " - nothing recorded as served"}
                                        {s.preset ? ` (preset ${s.preset})` : ""}
                                    </Typography>
                                ))}
                            </Box>

                            <Divider />

                            <Box>
                                <Box sx={{ display: "flex", alignItems: "center", gap: 1, mb: 0.5 }}>
                                    <PlayCircleOutlineIcon fontSize="small" color="success" />
                                    <Typography variant="subtitle2">Starts</Typography>
                                    <Chip size="small" label={plan.starting.length} />
                                </Box>
                                {plan.starting.length === 0 ? (
                                    <Typography variant="body2" color="text.secondary">Nothing is started.</Typography>
                                ) : plan.starting.map(s => (
                                    <Typography key={s.targetId} variant="body2" sx={{ py: 0.25 }}>
                                        <strong>{serverLabel(s)}</strong>
                                        {s.preset ? <> - LOAD <strong>{s.preset}</strong> (its last-good preset)</>
                                            : " - no last-good preset: left idle, LOAD one from its card afterwards"}
                                    </Typography>
                                ))}
                            </Box>

                            {(plan.unchanged.length > 0 || (plan.machines ?? []).length > 0) && <Divider />}
                            {plan.unchanged.length > 0 && (
                                <Box sx={{ display: "flex", alignItems: "center", gap: 0.5, flexWrap: "wrap" }}>
                                    <Typography variant="body2" color="text.secondary" sx={{ mr: 0.5 }}>Left running</Typography>
                                    {plan.unchanged.map(u => <AliasChip key={u.targetId} alias={u.alias} />)}
                                </Box>
                            )}
                            {(plan.machines ?? []).length > 0 && (
                                <Box sx={{ display: "flex", alignItems: "center", gap: 0.5, flexWrap: "wrap" }}>
                                    <Typography variant="body2" color="text.secondary" sx={{ mr: 0.5 }}>Machines touched</Typography>
                                    {plan.machines.map(m => <Chip key={m} size="small" label={m} />)}
                                </Box>
                            )}

                            <Alert severity={ends.length > 0 ? "warning" : "info"}>
                                {ends.length > 0
                                    ? <>Activating ends every request on <strong>{ends.join(" and ")}</strong>. A cluster takes minutes to load. Every integration is poked when it finishes.</>
                                    : "No running server is stopped. Every integration is poked when it finishes."}
                            </Alert>
                        </Box>
                    )}
                </DialogContent>
                <DialogActions>
                    <Button onClick={closeAsking}>
                        {following ? "Close" : "Cancel"}
                    </Button>
                    {!following && (
                        <Button variant="contained" color="warning" disabled={plan == null || starting || jobActive} onClick={activate}>
                            {ends.length > 0 ? `Stop ${ends.length} and activate` : "Activate"}
                        </Button>
                    )}
                </DialogActions>
            </Dialog>

            <Dialog open={form !== null} onClose={() => setForm(null)} maxWidth="sm" fullWidth>
                <DialogTitle>{form?.id ? `Edit ${form.name}` : "Add profile"}</DialogTitle>
                <DialogContent>
                    {form && (
                        <Box sx={{ display: "flex", flexDirection: "column", gap: 2, mt: 1 }}>
                            {formError && <Alert severity="error">{formError}</Alert>}
                            <TextField size="small" label="Name" required value={form.name}
                                onChange={e => setForm(f => f && ({ ...f, name: e.target.value }))} />
                            <TextField size="small" label="Description" value={form.description}
                                onChange={e => setForm(f => f && ({ ...f, description: e.target.value }))} />
                            <Box>
                                <Box sx={{ display: "flex", alignItems: "center", gap: 0.5 }}>
                                    <Typography variant="subtitle2">Model servers</Typography>
                                    <InfoTip title="An alias reaches exactly one server, and a machine belongs to at most one. An extra alias may be the alias of a server left out of this profile: whatever binds to it then reaches this server." />
                                </Box>
                                <Typography variant="body2" color="text.secondary" sx={{ mb: 1 }}>
                                    Pick the servers that run together, and the aliases that reach each one
                                    (comma-separated; its own alias by default).
                                </Typography>
                                {servers.length === 0 ? (
                                    <Typography variant="body2" color="text.secondary">
                                        No model servers yet. Add one under Model servers first.
                                    </Typography>
                                ) : servers.map(s => {
                                    const m = form.members[s.id] ?? { on: false, aliases: s.alias };
                                    return (
                                        <Box key={s.id} sx={{ display: "flex", alignItems: "center", gap: 1, py: 0.5 }}>
                                            <Checkbox size="small" checked={m.on} onChange={e => setMember(s.id, { on: e.target.checked })} />
                                            <Box sx={{ flex: 1, minWidth: 0 }}>
                                                <Typography variant="body2" fontWeight="medium">{s.displayName ?? s.alias}</Typography>
                                                <Typography variant="caption" color="text.secondary">
                                                    {[s.alias, s.kind, s.enabled ? null : "disabled"].filter(Boolean).join(" · ")}
                                                </Typography>
                                            </Box>
                                            <TextField size="small" label="Aliases" value={m.aliases} disabled={!m.on} sx={{ width: 220 }}
                                                onChange={e => setMember(s.id, { aliases: e.target.value })} />
                                        </Box>
                                    );
                                })}
                            </Box>
                            {form.isActive && (
                                <Alert severity="warning">
                                    This is the active profile: saving changes which aliases answer right away.
                                </Alert>
                            )}
                        </Box>
                    )}
                </DialogContent>
                <DialogActions>
                    <Button onClick={() => setForm(null)}>Cancel</Button>
                    <Button variant="contained" disabled={saving || !form?.name.trim()} onClick={save}>Save</Button>
                </DialogActions>
            </Dialog>
        </>
    );
};

export default ServingProfiles;
