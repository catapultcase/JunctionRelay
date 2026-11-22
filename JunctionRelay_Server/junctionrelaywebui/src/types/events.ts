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

import type { EventAction, EventTrigger } from './entities';

/** A trigger as GET /api/eventrules/{id} returns it: the model plus its sensor's name. */
export type RuleTrigger = Omit<EventTrigger, 'createdAt'> & { triggerSensorName?: string | null };

/** An action as GET /api/eventrules/{id} returns it: the model plus its sensor's and junction's names. */
export type RuleAction = Omit<EventAction, 'createdAt'> & {
    actionTargetSensorName?: string | null;
    actionJunctionName?: string | null;
};

/** An event rule with its triggers and actions, names resolved (Controller_EventRules.EnrichRuleWithNames). */
export interface RuleDetail {
    id: number;
    name: string;
    description?: string | null;
    enabled: boolean;
    triggerLogic: string;
    triggers: RuleTrigger[];
    actions: RuleAction[];
    lastTriggered?: string | null;
    triggerCount: number;
}
