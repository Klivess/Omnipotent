using Newtonsoft.Json;
using Omnipotent.Services.OmniTrader.Persistence;

namespace Omnipotent.Services.OmniTrader.Risk
{
    /// <summary>
    /// Keeps the kill switches and safe mode in the firm settings, so a deploy or a crash does not quietly
    /// let trading resume. What is stored is always read before it is written over: a change made while it
    /// could not be read is merged into it, never saved in its place.
    /// </summary>
    public sealed class EmergencyStateStore
    {
        internal const string SettingKey = "risk.emergency";
        private readonly EmergencyControls controls;
        private readonly FirmSettingsRepository settings;
        internal readonly SemaphoreSlim gate = new(1, 1);
        private bool storedRead;

        public EmergencyStateStore(EmergencyControls controls, FirmSettingsRepository settings)
        {
            this.controls = controls;
            this.settings = settings;
            // The state it is given was taken before the wait for the gate, and what is stored may have been
            // put back since; saving it would drop that. So it is taken again inside.
            controls.Persist = _ => SaveAsync();
        }

        /// <summary>Put back what was set before the restart. When it cannot be read, safe mode goes on:
        /// something may have been stopped on purpose.</summary>
        public async Task RestoreAsync(CancellationToken ct = default)
        {
            try
            {
                await gate.WaitAsync(ct);
                try { await ReadStoredAsync(ct); }
                finally { gate.Release(); }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                controls.EnterSafeMode($"The stored kill switches and safe mode could not be read at start-up ({ex.Message}). "
                    + "Check them on the Risk page, then clear safe mode.", "start-up");
            }
        }

        private async Task ReadStoredAsync(CancellationToken ct)
        {
            if (storedRead) return;
            var stored = await settings.GetAsync<EmergencyControlsState>(SettingKey, ct);
            if (stored != null) controls.RestoreState(stored);
            storedRead = true;
        }

        private async Task SaveAsync()
        {
            await gate.WaitAsync();
            try
            {
                if (!storedRead)
                {
                    try { await ReadStoredAsync(CancellationToken.None); }
                    catch (JsonException)
                    {
                        // No later read will do better, so it is kept under another key and saving goes on.
                        await settings.SetAsideAsync(SettingKey);
                        storedRead = true;
                    }
                }
                await settings.SetAsync(SettingKey, controls.ExportState());
            }
            finally { gate.Release(); }
        }
    }
}
