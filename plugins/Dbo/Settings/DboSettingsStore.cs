using System.Text.Json;
using NetPress.Settings;

namespace NetPress.Plugins.Dbo.Settings;

/// <summary>基于 NetPress ISettingStore 的 NP-DBO 设置持久化读写器。</summary>
internal sealed class DboSettingsStore(ISettingStore store)
{
    public async Task<DboSettings> ReadAsync(CancellationToken ct = default)
    {
        var saved = await store.GetAsync(DboIds.SettingsKey, DboJsonContext.Default.DboSettings, ct).ConfigureAwait(false);
        return (saved ?? DboSettings.Default).Normalize();
    }

    public async Task<DboSettings> SaveAsync(DboSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = settings.Normalize();
        var element = JsonSerializer.SerializeToElement(normalized, DboJsonContext.Default.DboSettings);
        await store.SaveAsync(DboIds.SettingsKey, element, owner: DboIds.Plugin, ct).ConfigureAwait(false);
        return normalized;
    }
}
