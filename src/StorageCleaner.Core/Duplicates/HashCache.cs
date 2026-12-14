namespace StorageCleaner.Core.Duplicates;

/// <summary>
/// Remembers file hashes across runs, keyed by (volume serial, file ID, size, last-write time), so a file that has
/// not changed is never read twice. Any change to the file's size or timestamp makes the old entry unreachable.
/// Stored as a small binary file; thread-safe.
/// </summary>
public sealed class HashCache
{
    public readonly record struct Key(uint Volume, long FileId, long Size, long LastWriteFileTime);

    private sealed class Entry
    {
        public byte[]? Partial;
        public byte[]? Full;
        public long LastUsed; // FILETIME, for pruning
    }

    private const int Magic = 0x48435343; // "SCCH"
    private const int Version = 1;
    public const int HashLength = 32;

    private readonly string? _path;
    private readonly int _maxEntries;
    private readonly Dictionary<Key, Entry> _entries = [];
    private bool _dirty;

    /// <param name="path">File to load from and save to; null for an in-memory cache.</param>
    public HashCache(string? path, int maxEntries = 1_000_000)
    {
        _path = path;
        _maxEntries = maxEntries;
        if (path is not null) Load(path);
    }

    public static string DefaultPath => Path.Join(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StorageCleaner", "hashes.bin");

    public int Count { get { lock (_entries) return _entries.Count; } }

    /// <summary>Forgets every hash and deletes the cache file (Settings → Clear). The next search hashes again.</summary>
    public void Clear()
    {
        lock (_entries)
        {
            _entries.Clear();
            _dirty = false;
            if (_path is not null) File.Delete(_path);
        }
    }

    public byte[]? GetPartial(Key key) => Get(key, full: false);
    public byte[]? GetFull(Key key) => Get(key, full: true);
    public void SetPartial(Key key, byte[] hash) => Set(key, hash, full: false);
    public void SetFull(Key key, byte[] hash) => Set(key, hash, full: true);

    private byte[]? Get(Key key, bool full)
    {
        if (key.Volume == 0 || key.FileId == 0 || key.LastWriteFileTime == 0) return null;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out var e)) return null;
            var h = full ? e.Full : e.Partial;
            if (h is not null) { e.LastUsed = DateTime.UtcNow.ToFileTimeUtc(); _dirty = true; }
            return h;
        }
    }

    private void Set(Key key, byte[] hash, bool full)
    {
        if (key.Volume == 0 || key.FileId == 0 || key.LastWriteFileTime == 0 || hash.Length != HashLength) return;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out var e)) _entries[key] = e = new Entry();
            if (full) e.Full = hash; else e.Partial = hash;
            e.LastUsed = DateTime.UtcNow.ToFileTimeUtc();
            _dirty = true;
        }
    }

    /// <summary>Writes the cache to disk (atomically, via a temporary file). Least recently used entries beyond the cap are dropped.</summary>
    public void Save()
    {
        if (_path is null) return;
        List<KeyValuePair<Key, Entry>> snapshot;
        lock (_entries)
        {
            if (!_dirty) return;
            snapshot = [.. _entries];
            _dirty = false;
        }
        if (snapshot.Count > _maxEntries)
            snapshot = [.. snapshot.OrderByDescending(kv => kv.Value.LastUsed).Take(_maxEntries)];

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string tmp = _path + ".tmp";
        using (var w = new BinaryWriter(File.Create(tmp)))
        {
            w.Write(Magic);
            w.Write(Version);
            w.Write(snapshot.Count);
            foreach (var (k, e) in snapshot)
            {
                w.Write(k.Volume);
                w.Write(k.FileId);
                w.Write(k.Size);
                w.Write(k.LastWriteFileTime);
                w.Write(e.LastUsed);
                byte flags = (byte)((e.Partial is null ? 0 : 1) | (e.Full is null ? 0 : 2));
                w.Write(flags);
                if (e.Partial is not null) w.Write(e.Partial);
                if (e.Full is not null) w.Write(e.Full);
            }
        }
        File.Move(tmp, _path, overwrite: true);
    }

    private void Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            using var r = new BinaryReader(File.OpenRead(path));
            if (r.ReadInt32() != Magic || r.ReadInt32() != Version) return;
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var key = new Key(r.ReadUInt32(), r.ReadInt64(), r.ReadInt64(), r.ReadInt64());
                var e = new Entry { LastUsed = r.ReadInt64() };
                byte flags = r.ReadByte();
                if ((flags & 1) != 0) e.Partial = r.ReadBytes(HashLength);
                if ((flags & 2) != 0) e.Full = r.ReadBytes(HashLength);
                _entries[key] = e;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            // A damaged or unreadable cache only costs re-hashing.
            _entries.Clear();
        }
    }
}
