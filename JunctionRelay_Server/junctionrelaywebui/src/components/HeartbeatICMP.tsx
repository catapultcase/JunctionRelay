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

import React from "react";
import { Typography, Paper, Alert } from "@mui/material";
import { HeartbeatComponentProps } from './HeartbeatProtocolSelector';

const HeartbeatICMP: React.FC<HeartbeatComponentProps> = () => {
    return (
        <Paper sx={{ p: 3 }}>
            <Typography variant="h6" gutterBottom>ICMP Ping Monitor</Typography>
            <Typography variant="body2" color="text.secondary" sx={{ mb: 2 }}>
                Simple network connectivity check using ICMP ping.
            </Typography>

            <Alert severity="info" sx={{ mt: 2 }}>
                ICMP ping only verifies network connectivity. No additional configuration needed.
                Uses device IP address automatically.
            </Alert>
        </Paper>
    );
};

export default HeartbeatICMP;