using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PaperTodo.Sync;

public static class SyncPaperStates
{
    public const string Active = "active";
    public const string Trashed = "trashed";
    public const string Purged = "purged";

    public static string Normalize(string? state) => state switch
    {
        Trashed => Trashed,
        Purged => Purged,
        _ => Active
    };
}

public static class SyncArrivalModes
{
    public const string EdgeCapsule = "edge_capsule";
    public const string Hidden = "hidden";

    public static string Normalize(string? mode) =>
        string.Equals(mode, Hidden, StringComparison.OrdinalIgnoreCase) ? Hidden : EdgeCapsule;
}

public sealed class SyncConfig
{
    public bool Enabled { get; set; }
    public string RoomId { get; set; } = "";
    public string SecretKey { get; set; } = "";
    public string BrokerUrl { get; set; } = CrossSyncCrypto.DefaultBrokerUrl;
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = Environment.MachineName;
    public string NewPaperArrivalMode { get; set; } = SyncArrivalModes.EdgeCapsule;
    public string GitHubRepo { get; set; } = "Curelove/PaperTodo";

    [JsonIgnore]
    public bool HasPairing => !string.IsNullOrWhiteSpace(RoomId) && !string.IsNullOrWhiteSpace(SecretKey);

    public void EnsureInitialized()
    {
        if (string.IsNullOrWhiteSpace(DeviceId))
        {
            DeviceId = CrossSyncCrypto.GenerateDeviceId("pc");
        }

        if (string.IsNullOrWhiteSpace(DeviceName))
        {
            DeviceName = "PC";
        }

        if (string.IsNullOrWhiteSpace(BrokerUrl))
        {
            BrokerUrl = CrossSyncCrypto.DefaultBrokerUrl;
        }

        NewPaperArrivalMode = SyncArrivalModes.Normalize(NewPaperArrivalMode);
    }

    public void EnsurePairingCredentials()
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(RoomId))
        {
            RoomId = CrossSyncCrypto.GenerateRoomId();
        }

        if (string.IsNullOrWhiteSpace(SecretKey))
        {
            SecretKey = CrossSyncCrypto.GenerateSecretKey();
        }
    }
}

public sealed class SyncTodoItemPayload
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public bool Done { get; set; }
    public int Order { get; set; }
}

/// <summary>
/// Portable content-only representation of a PaperTodo paper. Intentionally excludes all PC
/// screen coordinates, monitor identifiers, collapsed geometry, and external file paths so mobile
/// edits never corrupt desktop layout.
/// </summary>
public sealed class SyncPaperPayload
{
    public int Sv { get; set; } = 1;
    public string Id { get; set; } = "";
    public string Type { get; set; } = PaperTypes.Note;
    public string Title { get; set; } = "";
    public string Tag { get; set; } = "";
    public string Content { get; set; } = "";
    public List<SyncTodoItemPayload> Items { get; set; } = new();
    public int Order { get; set; }
    public bool PcVisible { get; set; } = true;
    public string State { get; set; } = SyncPaperStates.Active;
    public long TrashedAt { get; set; }
    public long PurgedAt { get; set; }
    public long Hlc { get; set; }
    public int Rev { get; set; }
    public string By { get; set; } = "";
}

public sealed class SyncPaperLedgerEntry
{
    public string Id { get; set; } = "";
    public long Hlc { get; set; }
    public int Rev { get; set; }
    public string By { get; set; } = "";
    public string State { get; set; } = SyncPaperStates.Active;
    public long TrashedAt { get; set; }
    public long PurgedAt { get; set; }
    public int Order { get; set; }
    public bool PcVisible { get; set; } = true;
    public string ContentHash { get; set; } = "";
    public int PublishedChunks { get; set; }
    public SyncPaperPayload? Snapshot { get; set; }
}

public sealed class SyncLedger
{
    public int Sv { get; set; } = 1;
    public long LastHlc { get; set; }
    public long TagsHlc { get; set; }
    public string TagsBy { get; set; } = "";
    public List<string> SavedTags { get; set; } = new();
    public Dictionary<string, SyncPaperLedgerEntry> Entries { get; set; } = new(StringComparer.Ordinal);

    public long NextHlc(long nowMs)
    {
        LastHlc = Math.Max(nowMs, LastHlc + 1);
        return LastHlc;
    }

    public void ObserveHlc(long remoteHlc)
    {
        if (remoteHlc > LastHlc)
        {
            LastHlc = remoteHlc;
        }
    }
}

public sealed class SyncManifestPaperMeta
{
    public long Hlc { get; set; }
    public int Rev { get; set; }
    public string By { get; set; } = "";
    public string State { get; set; } = SyncPaperStates.Active;
    public int Order { get; set; }
    public int Chunks { get; set; } = 1;
    public string Hash { get; set; } = "";
    public bool PcVisible { get; set; } = true;
}

public sealed class SyncManifestMessage
{
    public int Sv { get; set; } = 1;
    public string Dev { get; set; } = "";
    public string DevName { get; set; } = "";
    public long Ts { get; set; }
    public List<string> Tags { get; set; } = new();
    public long TagsHlc { get; set; }
    public string TagsBy { get; set; } = "";
    public Dictionary<string, SyncManifestPaperMeta> Papers { get; set; } = new(StringComparer.Ordinal);
}

public sealed class SyncChunkMessage
{
    public int Sv { get; set; } = 1;
    public string Id { get; set; } = "";
    public long Hlc { get; set; }
    public int Rev { get; set; }
    public string By { get; set; } = "";
    public int Index { get; set; }
    public int Total { get; set; }
    public string Hash { get; set; } = "";
    public string Data { get; set; } = "";
}

public sealed class SyncLiveMessage
{
    public int Sv { get; set; } = 1;
    public string Op { get; set; } = "";
    public string Dev { get; set; } = "";
    public long Ts { get; set; }
    public string? PaperId { get; set; }
    public List<string>? PaperIds { get; set; }
    public SyncPaperPayload? Paper { get; set; }
    public List<string>? Tags { get; set; }
    public long TagsHlc { get; set; }
    public string? TagsBy { get; set; }
}

/// <summary>
/// Pure, deterministic HLC version comparison, content hashing, chunking, and 30-day trash GC.
/// Shared by runtime service and automated tests.
/// </summary>
public static class CrossSyncProtocol
{
    // Keep every double-Base64 AES-GCM MQTT packet (~29 KB) safely in public EMQX's fast-path buffer.
    public const int MaxRawChunkUtf8Bytes = 16 * 1024;
    public const long TrashRetentionMs = 30L * 24 * 60 * 60 * 1000;
    public const long PurgedTombstoneRetentionMs = 180L * 24 * 60 * 60 * 1000;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Strict total ordering on entity versions: (Hlc, Rev, StateRank, By).
    /// Returns positive if incoming strictly beats current; 0 if equal; negative if stale.
    /// </summary>
    public static int CompareVersion(
        long incomingHlc, int incomingRev, string? incomingBy,
        long currentHlc, int currentRev, string? currentBy)
    {
        var cmp = incomingHlc.CompareTo(currentHlc);
        if (cmp != 0) return cmp;
        cmp = incomingRev.CompareTo(currentRev);
        if (cmp != 0) return cmp;
        return string.CompareOrdinal(incomingBy ?? "", currentBy ?? "");
    }

    public static bool IsIncomingNewer(
        long incomingHlc, int incomingRev, string? incomingBy,
        long currentHlc, int currentRev, string? currentBy)
    {
        return CompareVersion(incomingHlc, incomingRev, incomingBy, currentHlc, currentRev, currentBy) > 0;
    }

    public static SyncPaperPayload FromPaperData(
        PaperData paper,
        int order,
        long hlc,
        int rev,
        string deviceId,
        string state = SyncPaperStates.Active,
        long trashedAt = 0,
        long purgedAt = 0)
    {
        var items = new List<SyncTodoItemPayload>(paper.Items.Count);
        var ordered = paper.Items.OrderBy(i => i.Order).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var src = ordered[i];
            items.Add(new SyncTodoItemPayload
            {
                Id = string.IsNullOrWhiteSpace(src.Id) ? Guid.NewGuid().ToString("N") : src.Id,
                Text = src.Text ?? "",
                Done = src.Done,
                Order = i
            });
        }

        return new SyncPaperPayload
        {
            Sv = 1,
            Id = paper.Id,
            Type = paper.Type == PaperTypes.Todo ? PaperTypes.Todo : PaperTypes.Note,
            Title = paper.Title ?? "",
            Tag = PaperTitles.CleanTag(paper.Tag),
            Content = paper.Type == PaperTypes.Note
                ? MarkdownImageReferences.StripRenderMarkers(paper.Content ?? "")
                : "",
            Items = items,
            Order = order,
            PcVisible = paper.IsVisible,
            State = SyncPaperStates.Normalize(state),
            TrashedAt = trashedAt,
            PurgedAt = purgedAt,
            Hlc = hlc,
            Rev = rev,
            By = deviceId
        };
    }

    public static string ComputeContentHash(SyncPaperPayload payload)
    {
        var sb = new StringBuilder();
        sb.Append(payload.Type).Append('\u001f')
            .Append(payload.Title).Append('\u001f')
            .Append(payload.Tag).Append('\u001f')
            .Append(payload.State).Append('\u001f')
            .Append(payload.Order).Append('\u001f')
            .Append(payload.PcVisible ? '1' : '0').Append('\u001f')
            .Append(payload.Content).Append('\u001f');
        foreach (var item in payload.Items)
        {
            sb.Append(item.Id).Append(':')
                .Append(item.Done ? '1' : '0').Append(':')
                .Append(item.Order).Append(':')
                .Append(item.Text).Append('\u001e');
        }

        return CrossSyncCrypto.ComputeShortSha256(sb.ToString());
    }

    public static List<SyncChunkMessage> SplitIntoChunks(SyncPaperPayload payload)
    {
        var fullJson = JsonSerializer.Serialize(payload, JsonOptions);
        var fullBytes = Encoding.UTF8.GetBytes(fullJson);
        var fullHash = CrossSyncCrypto.ComputeShortSha256(fullJson);
        var totalChunks = Math.Max(1, (fullBytes.Length + MaxRawChunkUtf8Bytes - 1) / MaxRawChunkUtf8Bytes);
        var chunks = new List<SyncChunkMessage>(totalChunks);

        for (var i = 0; i < totalChunks; i++)
        {
            var offset = i * MaxRawChunkUtf8Bytes;
            var count = Math.Min(MaxRawChunkUtf8Bytes, fullBytes.Length - offset);
            var b64 = Convert.ToBase64String(fullBytes, offset, count);
            chunks.Add(new SyncChunkMessage
            {
                Sv = 1,
                Id = payload.Id,
                Hlc = payload.Hlc,
                Rev = payload.Rev,
                By = payload.By,
                Index = i,
                Total = totalChunks,
                Hash = fullHash,
                Data = b64
            });
        }

        return chunks;
    }

    public static SyncPaperPayload? TryReassembleChunks(IReadOnlyList<SyncChunkMessage> orderedChunks)
    {
        if (orderedChunks.Count == 0)
        {
            return null;
        }

        var expectedTotal = orderedChunks[0].Total;
        var expectedHash = orderedChunks[0].Hash;
        if (expectedTotal <= 0 || orderedChunks.Count != expectedTotal)
        {
            return null;
        }

        using var ms = new MemoryStream();
        for (var i = 0; i < expectedTotal; i++)
        {
            var chunk = orderedChunks[i];
            if (chunk.Index != i || chunk.Total != expectedTotal || !string.Equals(chunk.Hash, expectedHash, StringComparison.Ordinal))
            {
                return null;
            }

            try
            {
                var part = Convert.FromBase64String(chunk.Data ?? "");
                ms.Write(part, 0, part.Length);
            }
            catch
            {
                return null;
            }
        }

        var json = Encoding.UTF8.GetString(ms.ToArray());
        if (!string.Equals(CrossSyncCrypto.ComputeShortSha256(json), expectedHash, StringComparison.Ordinal))
        {
            return null;
        }

        return JsonSerializer.Deserialize<SyncPaperPayload>(json, JsonOptions);
    }

    /// <summary>
    /// Expires trashed papers older than 30 days into compact purged tombstones, and prunes
    /// purged tombstones older than 180 days. Returns true if any entry transitioned.
    /// </summary>
    public static bool RunTrashAndTombstoneGc(SyncLedger ledger, long nowMs, string deviceId)
    {
        var changed = false;
        var toRemove = new List<string>();

        foreach (var entry in ledger.Entries.Values)
        {
            if (entry.State == SyncPaperStates.Trashed &&
                entry.TrashedAt > 0 &&
                nowMs - entry.TrashedAt >= TrashRetentionMs)
            {
                var hlc = ledger.NextHlc(nowMs);
                entry.State = SyncPaperStates.Purged;
                entry.PurgedAt = nowMs;
                entry.Hlc = hlc;
                entry.Rev++;
                entry.By = deviceId;
                entry.Snapshot = new SyncPaperPayload
                {
                    Sv = 1,
                    Id = entry.Id,
                    State = SyncPaperStates.Purged,
                    PurgedAt = nowMs,
                    Hlc = hlc,
                    Rev = entry.Rev,
                    By = deviceId
                };
                entry.ContentHash = ComputeContentHash(entry.Snapshot);
                changed = true;
            }
            else if (entry.State == SyncPaperStates.Purged &&
                     entry.PurgedAt > 0 &&
                     nowMs - entry.PurgedAt >= PurgedTombstoneRetentionMs)
            {
                toRemove.Add(entry.Id);
            }
        }

        foreach (var id in toRemove)
        {
            ledger.Entries.Remove(id);
            changed = true;
        }

        return changed;
    }
}
