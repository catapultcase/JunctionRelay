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

import React, { useState, useEffect, useCallback } from 'react';
import {
    Box,
    Typography,
    TextField,
    Button,
    Chip,
    Alert,
    Divider,
    CircularProgress,
    Snackbar,
    FormControlLabel,
    Checkbox,
    Tooltip,
} from '@mui/material';
import { AlertColor } from '@mui/material/Alert';
import CheckCircleIcon from '@mui/icons-material/CheckCircle';
import LockIcon from '@mui/icons-material/Lock';
import LockOpenIcon from '@mui/icons-material/LockOpen';
import CancelIcon from '@mui/icons-material/Cancel';

interface McpTool {
    name: string;
    description: string;
}

interface McpStatus {
    enabled: boolean;
    configured: boolean;
    locked: boolean;
    keySource: 'database' | 'none';
    protection: 'dataprotection' | 'password' | null;
    route: string;
    transport: string;
    authRequired: boolean;
    serverAuthOpen: boolean;
    toolCount: number;
    tools: McpTool[];
    // The Integration key: accepted on /api/serving only (read a serving contract, report what was applied).
    integrationKey?: KeyState;
}

interface KeyState {
    enabled?: boolean;
    configured: boolean;
    locked: boolean;
    protection: 'dataprotection' | 'password' | null;
}

type Notify = (msg: string, severity?: AlertColor) => void;

// One key's unlock, set/replace and clear controls. The local key and the integration key are the
// same form over two sets of routes (`base`).
const KeyForm: React.FC<{
    base: string;
    label: string;
    helperText: string;
    clearLabel: string;
    clearedMessage: string;
    state: KeyState | null | undefined;
    notify: Notify;
    onChanged: () => Promise<void>;
}> = ({ base, label, helperText, clearLabel, clearedMessage, state, notify, onChanged }) => {
    const [busy, setBusy] = useState(false);
    const [key, setKey] = useState('');
    const [usePassword, setUsePassword] = useState(false);
    const [password, setPassword] = useState('');
    const [unlockPassword, setUnlockPassword] = useState('');

    const send = async (method: 'POST' | 'DELETE', path: string, body: unknown, ok: string) => {
        setBusy(true);
        try {
            const res = await fetch(path, {
                method,
                headers: { 'Content-Type': 'application/json' },
                body: body === undefined ? undefined : JSON.stringify(body),
            });
            if (!res.ok) {
                notify(await res.text() || `Request failed (${res.status})`, 'error');
                return false;
            }
            await onChanged();
            notify(ok);
            return true;
        } catch (err) {
            notify(err instanceof Error ? err.message : String(err), 'error');
            return false;
        } finally {
            setBusy(false);
        }
    };

    // The server rejects weak keys (24+ chars, 8+ distinct). Rather than make the
    // operator invent something that clears that bar, offer one. Shown in the clear so
    // it can be copied into the other app's config — it is about to be typed into
    // another app anyway, and it is only ever displayed before being saved.
    const handleGenerate = async () => {
        try {
            const res = await fetch(`${base}/suggest`);
            if (!res.ok) throw new Error('Could not generate a key');
            const { key: generated } = await res.json();
            setKey(generated);
        } catch {
            setKey('');
        }
    };

    const handleSave = async () => {
        if (!key.trim()) { notify('Enter a key first.', 'warning'); return; }
        if (usePassword && !password) { notify('Enter a password, or untick password protection.', 'warning'); return; }

        const done = await send('POST', base,
            { key: key.trim(), password: usePassword ? password : null },
            `${label} saved.`);
        if (done) { setKey(''); setPassword(''); setUsePassword(false); }
    };

    const handleUnlock = async () => {
        if (!unlockPassword) { notify('Enter the password.', 'warning'); return; }
        const done = await send('POST', `${base}/unlock`, { password: unlockPassword }, 'Unlocked.');
        if (done) setUnlockPassword('');
    };

    return (
        <>
            {state?.locked && (
                <Box sx={{ display: 'flex', gap: 1, alignItems: 'flex-start', mb: 2 }}>
                    <TextField
                        size="small" type="password" label="Password" value={unlockPassword}
                        onChange={(e) => setUnlockPassword(e.target.value)}
                        onKeyDown={(e) => { if (e.key === 'Enter') handleUnlock(); }}
                        sx={{ maxWidth: 280 }} disabled={busy}
                    />
                    <Button variant="contained" onClick={handleUnlock} disabled={busy}>Unlock</Button>
                </Box>
            )}

            <Typography variant="subtitle2" sx={{ mb: 1 }}>
                {state?.configured ? 'Replace key' : 'Set key'}
            </Typography>

            <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1.5, maxWidth: 520 }}>
                <Box sx={{ display: 'flex', gap: 1, alignItems: 'flex-start' }}>
                    <TextField
                        size="small" type="text" label={label} value={key}
                        onChange={(e) => setKey(e.target.value)}
                        disabled={busy}
                        sx={{ flex: 1 }}
                        helperText={helperText}
                    />
                    <Button variant="outlined" onClick={handleGenerate} disabled={busy} sx={{ mt: 0.5 }}>
                        Generate
                    </Button>
                </Box>

                <Tooltip title="Encrypts the key with a password only you know. The server cannot use the key after a restart until you unlock it here.">
                    <FormControlLabel
                        control={
                            <Checkbox
                                checked={usePassword}
                                onChange={(e) => setUsePassword(e.target.checked)}
                                disabled={busy}
                            />
                        }
                        label="Protect with a password"
                    />
                </Tooltip>

                {usePassword && (
                    <>
                        <TextField
                            size="small" type="password" label="Password" value={password}
                            onChange={(e) => setPassword(e.target.value)}
                            disabled={busy}
                        />
                        <Alert severity="warning">
                            The password is <strong>never stored</strong>. If you lose it the key cannot
                            be recovered &mdash; you would set a new one. The endpoint will also be locked
                            after every restart until you unlock it.
                        </Alert>
                    </>
                )}

                <Box sx={{ display: 'flex', gap: 1 }}>
                    <Button variant="contained" onClick={handleSave} disabled={busy}>
                        {state?.configured ? 'Replace' : 'Save'}
                    </Button>
                    {state?.configured && (
                        <Button
                            variant="outlined" color="error" disabled={busy}
                            onClick={() => send('DELETE', base, undefined, clearedMessage)}
                        >
                            {clearLabel}
                        </Button>
                    )}
                </Box>
            </Box>
        </>
    );
};


const Settings_LabMcp: React.FC = () => {
    const [status, setStatus] = useState<McpStatus | null>(null);
    const [loading, setLoading] = useState(true);

    const [snack, setSnack] = useState<string | null>(null);
    const [snackSeverity, setSnackSeverity] = useState<AlertColor>('success');

    const notify: Notify = (msg, severity = 'success') => {
        setSnackSeverity(severity);
        setSnack(msg);
    };

    const load = useCallback(async () => {
        try {
            const res = await fetch('/api/lab/mcp/status');
            if (res.ok) setStatus(await res.json());
        } catch {
            /* status is supplementary - a failure here must not blank the card */
        } finally {
            setLoading(false);
        }
    }, []);

    useEffect(() => { load(); }, [load]);

    if (loading) {
        return <Box sx={{ display: 'flex', justifyContent: 'center', py: 3 }}><CircularProgress /></Box>;
    }

    const integration = status?.integrationKey;

    return (
        <Box>
            <Typography variant="body2" color="text.secondary" sx={{ mb: 2 }}>
                Gives AI assistants structured access to your Lab inventory over MCP. The key is
                required on every request and is stored encrypted &mdash; it is never displayed again
                once saved.
            </Typography>
            <Typography variant="body2" color="text.secondary" sx={{ mb: 2 }}>
                Two keys, for two kinds of client. The <strong>MCP key</strong> is for AI assistants
                that manage the lab: it opens every tool, including the ones that load and swap
                models. The <strong>Integration key</strong> below is for OpenCode, Open WebUI,
                ClankerShift Clankers and your own scripts. Give integrations the Integration key,
                never the MCP key.
            </Typography>

            {/* Current state */}
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexWrap: 'wrap', mb: 2 }}>
                <Chip
                    size="small"
                    icon={status?.enabled ? <CheckCircleIcon /> : <CancelIcon />}
                    label={status?.enabled ? 'Serving' : status?.locked ? 'Locked' : 'Not configured'}
                    color={status?.enabled ? 'success' : status?.locked ? 'warning' : 'default'}
                    variant="outlined"
                />
                {status?.configured && (
                    <Chip
                        size="small"
                        icon={status.protection === 'password' ? <LockIcon /> : <LockOpenIcon />}
                        label={status.protection === 'password' ? 'Password protected' : 'Encrypted at rest'}
                        variant="outlined"
                    />
                )}
                <Chip size="small" label={status?.route ?? '/mcp'} sx={{ fontFamily: 'monospace' }} variant="outlined" />
                {status?.enabled && (
                    <Chip size="small" label={`${status.toolCount} ${status.toolCount === 1 ? 'tool' : 'tools'}`} variant="outlined" />
                )}
            </Box>

            {status?.serverAuthOpen && (
                <Alert severity="info" sx={{ mb: 2 }}>
                    Server auth mode is <strong>none</strong>, so the whole JunctionRelay API is
                    already open on your network &mdash; this key is not the weakest link. Noted for
                    awareness only; it does not restrict anything here.
                </Alert>
            )}

            {status?.locked && (
                <Alert severity="warning" sx={{ mb: 2 }}>
                    <strong>The key is password protected and locked.</strong> The endpoint returns
                    nothing until it is unlocked, so assistants will report the lab tools as
                    unavailable. This happens after every server restart &mdash; the password is never
                    stored.
                </Alert>
            )}

            <Divider sx={{ my: 2 }} />

            <KeyForm
                base="/api/lab/mcp/key"
                label="MCP key"
                helperText="At least 24 characters. This key is the only thing protecting the MCP endpoint, which is often reachable from the internet — generate one rather than inventing it."
                clearLabel="Clear"
                clearedMessage="MCP key cleared. The endpoint no longer responds."
                state={status}
                notify={notify}
                onChanged={load}
            />

            {/* Integration key */}
            <Divider sx={{ my: 2 }} />
            <Typography variant="subtitle1" sx={{ mb: 0.5 }}>Integration key</Typography>
            <Typography variant="body2" color="text.secondary" sx={{ mb: 2 }}>
                A read-only key for integrations (OpenCode, Open WebUI, ClankerShift Clankers and
                your own scripts): it can read what each model server is serving and report what was
                applied (<code>/api/serving</code>), and nothing else. It is refused on{' '}
                <code>/mcp</code>, so it cannot load or swap a model. Give integrations this key, not
                the MCP key. Stored encrypted and never displayed again once saved.
            </Typography>

            <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexWrap: 'wrap', mb: 2 }}>
                <Chip
                    size="small"
                    icon={integration?.enabled ? <CheckCircleIcon /> : <CancelIcon />}
                    label={integration?.enabled ? 'Serving' : integration?.locked ? 'Locked' : 'Not configured'}
                    color={integration?.enabled ? 'success' : integration?.locked ? 'warning' : 'default'}
                    variant="outlined"
                />
                {integration?.configured && (
                    <Chip
                        size="small"
                        icon={integration.protection === 'password' ? <LockIcon /> : <LockOpenIcon />}
                        label={integration.protection === 'password' ? 'Password protected' : 'Encrypted at rest'}
                        variant="outlined"
                    />
                )}
                <Chip size="small" label="/api/serving" sx={{ fontFamily: 'monospace' }} variant="outlined" />
            </Box>

            <KeyForm
                base="/api/lab/mcp/integration-key"
                label="Integration key"
                helperText="At least 24 characters. Generate one, save it, and put it in each integration's key file or key setting (OpenCode's keyFile, Open WebUI's JR_KEY, a Clanker's secret file)."
                clearLabel="Revoke"
                clearedMessage="Integration key revoked. Integrations using it are refused."
                state={integration}
                notify={notify}
                onChanged={load}
            />

            {/* Tools actually being served */}
            {status?.enabled && status.tools.length > 0 && (
                <>
                    <Divider sx={{ my: 2 }} />
                    <Typography variant="subtitle2" sx={{ mb: 1 }}>Exposed tools</Typography>
                    {status.tools.map((t) => (
                        <Box key={t.name} sx={{ mb: 1 }}>
                            <Chip size="small" label={t.name} sx={{ fontFamily: 'monospace', mr: 1 }} />
                            <Typography variant="caption" color="text.secondary">{t.description}</Typography>
                        </Box>
                    ))}
                </>
            )}

            <Snackbar
                open={!!snack} autoHideDuration={5000} onClose={() => setSnack(null)}
                anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
            >
                <Alert severity={snackSeverity} onClose={() => setSnack(null)}>{snack}</Alert>
            </Snackbar>
        </Box>
    );
};

export default Settings_LabMcp;
