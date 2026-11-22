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

import React from 'react';
import { Box, Typography } from '@mui/material';
import Service_MQTT from './Service_MQTT';
import Service_HomeAssistant from './Service_HomeAssistant';
import Service_Grafana from './Service_Grafana';
import { Service } from '../types/entities';
import { ServiceFieldUpdate } from '../types/services';

interface Service_ConfigurationSectionProps {
    serviceData: Service;
    editMode: boolean;
    isLocked: boolean;
    onServiceUpdate: ServiceFieldUpdate;
    onShowSnackbar: (message: string, severity?: "success" | "error" | "info" | "warning") => void;
}

const Service_ConfigurationSection: React.FC<Service_ConfigurationSectionProps> = ({
    serviceData,
    editMode,
    isLocked,
    onServiceUpdate,
    onShowSnackbar
}) => {
    const renderServiceSpecificConfiguration = () => {
        const serviceType = serviceData?.type?.toLowerCase();

        switch (serviceType) {
            case 'mqtt broker':
                return (
                    <Service_MQTT
                        serviceData={serviceData}
                        editMode={editMode}
                        isLocked={isLocked}
                        onServiceUpdate={onServiceUpdate}
                        onShowSnackbar={onShowSnackbar}
                    />
                );

            case 'homeassistant':
                return (
                    <Service_HomeAssistant
                        serviceData={serviceData}
                        editMode={editMode}
                        isLocked={isLocked}
                        onServiceUpdate={onServiceUpdate}
                        onShowSnackbar={onShowSnackbar}
                    />
                );

            case 'grafana':
                return (
                    <Service_Grafana
                        serviceData={serviceData}
                        editMode={editMode}
                        isLocked={isLocked}
                        onServiceUpdate={onServiceUpdate}
                        onShowSnackbar={onShowSnackbar}
                    />
                );

            default:
                return (
                    <Box sx={{
                        p: 2,
                        bgcolor: 'action.hover',
                        borderRadius: 1,
                        textAlign: 'center'
                    }}>
                        <Typography variant="body2" color="text.secondary">
                            No specific configuration available for service type: {serviceData?.type}
                        </Typography>
                    </Box>
                );
        }
    };

    return (
        <Box>
            <Typography variant="subtitle2" sx={{ mb: 2, fontWeight: 'medium' }}>
                {serviceData?.type} Configuration
            </Typography>

            {renderServiceSpecificConfiguration()}
        </Box>
    );
};

export default Service_ConfigurationSection;