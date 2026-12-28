using System.Collections.Concurrent;

namespace NetPress.Plugins.CloudMedia.Storage;

/// <summary>内存索引条目（不可变值快照）。</summary>
internal sealed record CloudObjectEntry(
    string LocalPath,
    string RemoteKey,
    long? MediaId,
    string SyncState,
    bool LocalExists,
    bool IsExternalImport,
    long SizeBytes)
{
    public bool IsSynced => string.Equals(SyncState, CloudMediaIds.SyncStates.Synced, StringComparison.Ordinal);
}

/// <summary>进程内线程安全双向索引（local_path &lt;-&gt; remote_key）与同路径轻量占位互斥。</summary>
internal sealed class CloudObjectIndex
{
    private readonly ConcurrentDictionary<string, CloudObjectEntry> _byLocalPath = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _remoteKeyToLocalPath = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _inFlightCreates = new(StringComparer.Ordinal);

    public int Count => _byLocalPath.Count;

    public void Clear()
    {
        _byLocalPath.Clear();
        _remoteKeyToLocalPath.Clear();
    }

    public void LoadSnapshot(IEnumerable<CloudObjectEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        Clear();
        foreach (var entry in entries)
        {
            Upsert(entry);
        }
    }

    public void Upsert(CloudObjectEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (_byLocalPath.TryGetValue(entry.LocalPath, out var previous)
            && !string.Equals(previous.RemoteKey, entry.RemoteKey, StringComparison.Ordinal))
        {
            _remoteKeyToLocalPath.TryRemove(new KeyValuePair<string, string>(previous.RemoteKey, entry.LocalPath));
        }

        _byLocalPath[entry.LocalPath] = entry;
        if (!string.IsNullOrEmpty(entry.RemoteKey))
        {
            _remoteKeyToLocalPath[entry.RemoteKey] = entry.LocalPath;
        }
    }

    public void Remove(string localPath)
    {
        if (_byLocalPath.TryRemove(localPath, out var removed) && !string.IsNullOrEmpty(removed.RemoteKey))
        {
            _remoteKeyToLocalPath.TryRemove(new KeyValuePair<string, string>(removed.RemoteKey, localPath));
        }
    }

    public bool ContainsLocalPath(string localPath) => _byLocalPath.ContainsKey(localPath);

    public bool ContainsRemoteKey(string remoteKey) => _remoteKeyToLocalPath.ContainsKey(remoteKey);

    public bool TryGetByLocalPath(string localPath, out CloudObjectEntry entry) =>
        _byLocalPath.TryGetValue(localPath, out entry!);

    public bool TryGetLocalPathByRemoteKey(string remoteKey, out string localPath) =>
        _remoteKeyToLocalPath.TryGetValue(remoteKey, out localPath!);

    public bool TryReserveCreate(string localPath) => _inFlightCreates.TryAdd(localPath, 0);

    public void ReleaseCreate(string localPath) => _inFlightCreates.TryRemove(localPath, out _);
}
