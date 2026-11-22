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
    // The speed bands (red / amber / green) the Models pages colour by: decode tok/s and prefill
    // tok/s, each a green floor and an amber floor. Settings, so the user (page pencil) or Claude
    // (models_set_bands) can move them without a build.
    public record Model_Models_Bands(double GenGreen, double GenAmber, double PrefillGreen, double PrefillAmber);

    public static class Service_Models_Bands
    {
        public static readonly Model_Models_Bands Defaults = new(50, 30, 2000, 1000);
        private const string KGenGreen = "models_band_gen_green", KGenAmber = "models_band_gen_amber",
                             KPreGreen = "models_band_prefill_green", KPreAmber = "models_band_prefill_amber";

        public static async Task<Model_Models_Bands> LoadAsync(IService_Settings s)
        {
            async Task<double> Get(string k, double d) =>
                double.TryParse(await s.GetSettingAsync(k), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : d;
            return new(await Get(KGenGreen, Defaults.GenGreen), await Get(KGenAmber, Defaults.GenAmber),
                       await Get(KPreGreen, Defaults.PrefillGreen), await Get(KPreAmber, Defaults.PrefillAmber));
        }

        // null = the reason it was refused.
        public static string? Validate(Model_Models_Bands b) =>
            b.GenAmber <= 0 || b.PrefillAmber <= 0 ? "amber floors must be above 0"
            : b.GenGreen <= b.GenAmber ? "decode green must be above decode amber"
            : b.PrefillGreen <= b.PrefillAmber ? "prefill green must be above prefill amber"
            : null;

        public static async Task SaveAsync(IService_Settings s, Model_Models_Bands b)
        {
            string F(double v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await s.SetSettingAsync(KGenGreen, F(b.GenGreen), "Models pages: decode tok/s at or above this is green");
            await s.SetSettingAsync(KGenAmber, F(b.GenAmber), "Models pages: decode tok/s at or above this is amber, below it red");
            await s.SetSettingAsync(KPreGreen, F(b.PrefillGreen), "Models pages: prefill tok/s at or above this is green");
            await s.SetSettingAsync(KPreAmber, F(b.PrefillAmber), "Models pages: prefill tok/s at or above this is amber, below it red");
        }

        public static string Describe(Model_Models_Bands b) =>
            $"Bands: decode >={b.GenGreen:0.##} tok/s green, {b.GenAmber:0.##}-{b.GenGreen:0.##} amber, below {b.GenAmber:0.##} red. " +
            $"Prefill >={b.PrefillGreen:0.##} tok/s green, {b.PrefillAmber:0.##}-{b.PrefillGreen:0.##} amber, below {b.PrefillAmber:0.##} red.";
    }
}
