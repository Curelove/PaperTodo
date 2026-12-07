using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;

namespace PaperTodo.Sync;

public enum CrossSyncConnectionState
{
    Disabled,
    Connecting,
    Connected,
    Reconnecting,
    Error
}

public sealed record RemoteSyncChanges(
    IReadOnlyList<SyncPaperPayload> UpsertedPapers,
    IReadOnlyList<string> TrashedOrPurgedPaperIds,
    IReadOnlyList<string>? UpdatedSavedTags);

/// <summary>
/// Full PC-side bidirectional cross-device sync engine for PaperTodo.
/// Uses China-direct E2EE MQTT over WebSocket with per-paper independent chunked topics and
/// HLC entity-version ledger so large notes never hit the 64 KB retained limit and deleted notes
/// never resurrect.
/// </summary>
public sealed class CrossSyncService : IDisposable
{
    public const string ConfigFileName = "sync-config.json";
    public const string LedgerFileName = "sync-ledger.json";

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly string _dataDirectory;
    private readonly string _configPath;
    private readonly string _ledgerPath;
    private readonly object _gate = new();
    private readonly MqttWebSocketClient _mqtt = new();
    private readonly ConcurrentDictionary<string, ChunkAssemblyBucket> _incomingChunks = new(StringComparer.Ordinal);
    private readonly List<string> _activityLog = new();

    private SyncConfig _config = new();
    private SyncLedger _ledger = new();
    private byte[] _aesKey = Array.Empty<byte>();
    private string _topicRoot = "";
    private CancellationTokenSource? _runCts;
    private Task? _connectionLoopTask;
    private CrossSyncConnectionState _connectionState = CrossSyncConnectionState.Disabled;
    private string _statusDetail = "";
    private bool _disposed;

    public event Action<CrossSyncConnectionState, string>? StatusChanged;
    public event Action<RemoteSyncChanges>? RemoteChangesReceived;
    public event Action? LedgerChanged;

    public CrossSyncService(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _configPath = Path.Combine(_dataDirectory, ConfigFileName);
        _ledgerPath = Path.Combine(_dataDirectory, LedgerFileName);

        LoadConfigAndLedger();
        _mqtt.MessageReceived += OnMqttMessageReceived;
        _mqtt.Disconnected += OnMqttDisconnected;
    }

    public SyncConfig ConfigSnapshot
    {
        get
        {
            lock (_gate)
            {
                return new SyncConfig
                {
                    Enabled = _config.Enabled,
                    RoomId = _config.RoomId,
                    SecretKey = _config.SecretKey,
                    BrokerUrl = _config.BrokerUrl,
                    DeviceId = _config.DeviceId,
                    DeviceName = _config.DeviceName,
                    NewPaperArrivalMode = _config.NewPaperArrivalMode,
                    GitHubRepo = _config.GitHubRepo
                };
            }
        }
    }

    public CrossSyncConnectionState ConnectionState
    {
        get { lock (_gate) return _connectionState; }
    }

    public string StatusDetail
    {
        get { lock (_gate) return _statusDetail; }
    }

    public IReadOnlyList<string> RecentActivity
    {
        get { lock (_gate) return _activityLog.ToList(); }
    }

    public IReadOnlyList<SyncPaperLedgerEntry> GetTrashedEntries()
    {
        lock (_gate)
        {
            return _ledger.Entries.Values
                .Where(e => e.State == SyncPaperStates.Trashed && e.Snapshot != null)
                .OrderByDescending(e => e.TrashedAt)
                .ToList();
        }
    }

    public int ActiveLedgerCount
    {
        get
        {
            lock (_gate)
            {
                return _ledger.Entries.Values.Count(e => e.State == SyncPaperStates.Active);
            }
        }
    }

    public string GetPairingUri()
    {
        lock (_gate)
        {
            _config.EnsurePairingCredentials();
            SaveConfigLocked();
            return CrossSyncCrypto.BuildPairingUri(_config.RoomId, _config.SecretKey, _config.BrokerUrl);
        }
    }

    public void StartIfEnabled(AppState initialState)
    {
        bool shouldRun;
        lock (_gate)
        {
            if (_disposed) return;
            _config.EnsureInitialized();
            if (!_config.Enabled)
            {
                SetStatusLocked(CrossSyncConnectionState.Disabled, "");
                return;
            }

            _config.EnsurePairingCredentials();
            SaveConfigLocked();
            ReconcileLocalStateLocked(initialState, out _, out _);
            shouldRun = true;
        }

        if (shouldRun)
        {
            StartConnectionLoop();
        }
    }

    public void SetEnabled(bool enabled, AppState currentState)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _config.Enabled = enabled;
            if (enabled)
            {
                _config.EnsurePairingCredentials();
                ReconcileLocalStateLocked(currentState, out _, out _);
            }
            SaveConfigLocked();
        }

        if (enabled)
        {
            LogActivity("已开启跨端双向同步");
            StartConnectionLoop();
        }
        else
        {
            LogActivity("已暂停跨端同步");
            StopConnectionLoop();
            SetStatus(CrossSyncConnectionState.Disabled, "");
        }
    }

    public void SetNewPaperArrivalMode(string mode)
    {
        lock (_gate)
        {
            _config.NewPaperArrivalMode = SyncArrivalModes.Normalize(mode);
            SaveConfigLocked();
        }
    }

    public bool ApplyPairingCode(string rawCode, AppState currentState)
    {
        if (!CrossSyncCrypto.TryParsePairingCode(rawCode, out var roomId, out var secretKey, out var brokerUrl))
        {
            return false;
        }

        bool wasEnabled;
        lock (_gate)
        {
            _config.RoomId = roomId;
            _config.SecretKey = secretKey;
            _config.BrokerUrl = brokerUrl;
            _config.Enabled = true;
            _config.EnsureInitialized();
            SaveConfigLocked();
            ReconcileLocalStateLocked(currentState, out _, out _);
            wasEnabled = _config.Enabled;
        }

        LogActivity("已导入新配对密钥并重连");
        if (wasEnabled)
        {
            StartConnectionLoop();
        }
        return true;
    }

    public void RegeneratePairingCredentials(AppState currentState)
    {
        bool enabled;
        lock (_gate)
        {
            _config.RoomId = CrossSyncCrypto.GenerateRoomId();
            _config.SecretKey = CrossSyncCrypto.GenerateSecretKey();
            _config.EnsureInitialized();
            SaveConfigLocked();
            if (_config.Enabled)
            {
                ReconcileLocalStateLocked(currentState, out _, out _);
            }
            enabled = _config.Enabled;
        }

        LogActivity("已重置配对房间与端到端加密密钥");
        if (enabled)
        {
            StartConnectionLoop();
        }
    }

    /// <summary>
    /// Diffs current PC <see cref="AppState"/> against the persisted ledger and publishes only
    /// papers/tags whose content actually changed.
    /// </summary>
    public void NotifyLocalStateChanged(AppState state)
    {
        List<SyncPaperPayload> changedPapers;
        bool tagsChanged;
        List<string> savedTags;
        long tagsHlc;
        string devId;

        lock (_gate)
        {
            if (_disposed || !_config.Enabled) return;
            ReconcileLocalStateLocked(state, out changedPapers, out tagsChanged);
            savedTags = _ledger.SavedTags.ToList();
            tagsHlc = _ledger.TagsHlc;
            devId = _config.DeviceId;
        }

        if (changedPapers.Count == 0 && !tagsChanged)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            if (!_mqtt.IsConnected) return;
            try
            {
                foreach (var paper in changedPapers)
                {
                    await PublishPaperAndLiveSignalAsync(paper, CancellationToken.None);
                }

                if (tagsChanged)
                {
                    await PublishLiveMessageAsync(new SyncLiveMessage
                    {
                        Sv = 1,
                        Op = "tags_updated",
                        Dev = devId,
                        Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Tags = savedTags,
                        TagsHlc = tagsHlc,
                        TagsBy = devId
                    }, CancellationToken.None);
                }

                await PublishManifestAsync(CancellationToken.None);
            }
            catch
            {
            }
        });
    }

    /// <summary>
    /// Marks a paper as trashed (30-day sync trash) when deleted on PC and broadcasts it.
    /// </summary>
    public void NotifyLocalPaperDeleted(PaperData paper)
    {
        SyncPaperPayload trashedPayload;
        lock (_gate)
        {
            if (_disposed || !_config.Enabled) return;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var hlc = _ledger.NextHlc(nowMs);
            var existingRev = _ledger.Entries.TryGetValue(paper.Id, out var prev) ? prev.Rev : 0;
            var order = prev?.Order ?? 0;

            trashedPayload = CrossSyncProtocol.FromPaperData(
                paper,
                order,
                hlc,
                existingRev + 1,
                _config.DeviceId,
                state: SyncPaperStates.Trashed,
                trashedAt: nowMs);

            var hash = CrossSyncProtocol.ComputeContentHash(trashedPayload);
            _ledger.Entries[paper.Id] = new SyncPaperLedgerEntry
            {
                Id = paper.Id,
                Hlc = hlc,
                Rev = trashedPayload.Rev,
                By = _config.DeviceId,
                State = SyncPaperStates.Trashed,
                TrashedAt = nowMs,
                Order = order,
                PcVisible = paper.IsVisible,
                ContentHash = hash,
                PublishedChunks = prev?.PublishedChunks ?? 0,
                Snapshot = trashedPayload
            };
            SaveLedgerLocked();
        }

        LedgerChanged?.Invoke();
        var delTitle = PaperTitles.CleanCustomTitle(paper.Title);
        LogActivity($"已移入跨端回收站：{(delTitle.Length > 0 ? delTitle : paper.Id[..Math.Min(6, paper.Id.Length)])}");

        _ = Task.Run(async () =>
        {
            if (!_mqtt.IsConnected) return;
            try
            {
                await PublishPaperAndLiveSignalAsync(trashedPayload, CancellationToken.None);
                await PublishManifestAsync(CancellationToken.None);
            }
            catch
            {
            }
        });
    }

    public SyncPaperPayload? RestoreFromTrash(string paperId)
    {
        SyncPaperPayload restored;
        lock (_gate)
        {
            if (!_ledger.Entries.TryGetValue(paperId, out var entry) ||
                entry.State != SyncPaperStates.Trashed ||
                entry.Snapshot == null)
            {
                return null;
            }

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var hlc = _ledger.NextHlc(nowMs);
            var snap = entry.Snapshot;
            restored = new SyncPaperPayload
            {
                Sv = 1,
                Id = snap.Id,
                Type = snap.Type,
                Title = snap.Title,
                Tag = snap.Tag,
                Content = snap.Content,
                Items = snap.Items,
                Order = snap.Order,
                PcVisible = true,
                State = SyncPaperStates.Active,
                TrashedAt = 0,
                PurgedAt = 0,
                Hlc = hlc,
                Rev = entry.Rev + 1,
                By = _config.DeviceId
            };

            entry.State = SyncPaperStates.Active;
            entry.TrashedAt = 0;
            entry.Hlc = hlc;
            entry.Rev = restored.Rev;
            entry.By = _config.DeviceId;
            entry.PcVisible = true;
            entry.Snapshot = restored;
            entry.ContentHash = CrossSyncProtocol.ComputeContentHash(restored);
            SaveLedgerLocked();
        }

        LedgerChanged?.Invoke();
        LogActivity("已从跨端回收站还原纸片");

        _ = Task.Run(async () =>
        {
            if (!_mqtt.IsConnected) return;
            try
            {
                await PublishPaperAndLiveSignalAsync(restored, CancellationToken.None);
                await PublishManifestAsync(CancellationToken.None);
            }
            catch
            {
            }
        });

        return restored;
    }

    public bool PurgeFromTrash(string paperId)
    {
        SyncPaperPayload purged;
        int oldChunks;
        lock (_gate)
        {
            if (!_ledger.Entries.TryGetValue(paperId, out var entry) || entry.State != SyncPaperStates.Trashed)
            {
                return false;
            }

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var hlc = _ledger.NextHlc(nowMs);
            oldChunks = Math.Max(1, entry.PublishedChunks);
            purged = new SyncPaperPayload
            {
                Sv = 1,
                Id = entry.Id,
                State = SyncPaperStates.Purged,
                PurgedAt = nowMs,
                Hlc = hlc,
                Rev = entry.Rev + 1,
                By = _config.DeviceId
            };

            entry.State = SyncPaperStates.Purged;
            entry.TrashedAt = 0;
            entry.PurgedAt = nowMs;
            entry.Hlc = hlc;
            entry.Rev = purged.Rev;
            entry.By = _config.DeviceId;
            entry.Snapshot = purged;
            entry.ContentHash = CrossSyncProtocol.ComputeContentHash(purged);
            SaveLedgerLocked();
        }

        LedgerChanged?.Invoke();
        LogActivity("已彻底清空回收站条目");

        _ = Task.Run(async () =>
        {
            if (!_mqtt.IsConnected) return;
            try
            {
                await PublishPaperAndLiveSignalAsync(purged, CancellationToken.None, clearExcessChunksUpTo: oldChunks);
                await PublishManifestAsync(CancellationToken.None);
            }
            catch
            {
            }
        });

        return true;
    }

    public void RequestImmediateFullSync(AppState state)
    {
        lock (_gate)
        {
            if (!_config.Enabled) return;
            ReconcileLocalStateLocked(state, out _, out _);
        }

        _ = Task.Run(async () =>
        {
            if (!_mqtt.IsConnected)
            {
                StartConnectionLoop();
                return;
            }

            try
            {
                await PublishAllEntriesAndManifestAsync(CancellationToken.None);
                await PublishLiveMessageAsync(new SyncLiveMessage
                {
                    Sv = 1,
                    Op = "sync_req",
                    Dev = ConfigSnapshot.DeviceId,
                    Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                }, CancellationToken.None);
                LogActivity("已完成一次全量双向对账");
            }
            catch
            {
            }
        });
    }

    private void StartConnectionLoop()
    {
        StopConnectionLoop();
        CancellationToken token;
        lock (_gate)
        {
            if (_disposed || !_config.Enabled || !_config.HasPairing) return;
            _aesKey = CrossSyncCrypto.DeriveAesKey(_config.SecretKey);
            _topicRoot = CrossSyncCrypto.DeriveTopicRoot(_config.RoomId, _config.SecretKey);
            _runCts = new CancellationTokenSource();
            token = _runCts.Token;
        }

        _connectionLoopTask = Task.Run(() => ConnectionLoopAsync(token), token);
    }

    private void StopConnectionLoop()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _runCts;
            _runCts = null;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        _ = _mqtt.DisconnectAsync();
    }

    private async Task ConnectionLoopAsync(CancellationToken ct)
    {
        var backoffMs = 2000;
        while (!ct.IsCancellationRequested)
        {
            var cfg = ConfigSnapshot;
            if (!cfg.Enabled || !cfg.HasPairing)
            {
                SetStatus(CrossSyncConnectionState.Disabled, "");
                return;
            }

            SetStatus(
                backoffMs <= 2000 ? CrossSyncConnectionState.Connecting : CrossSyncConnectionState.Reconnecting,
                cfg.BrokerUrl);

            var brokers = string.Equals(cfg.BrokerUrl, CrossSyncCrypto.DefaultBrokerUrl, StringComparison.OrdinalIgnoreCase)
                ? new[] { CrossSyncCrypto.DefaultBrokerUrl, CrossSyncCrypto.FallbackBrokerUrl }
                : new[] { cfg.BrokerUrl };

            var connected = false;
            Exception? lastError = null;

            foreach (var broker in brokers)
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    var clientId = $"ptpc_{cfg.DeviceId}_{Random.Shared.Next(1000, 9999)}";
                    await _mqtt.ConnectAsync(broker, clientId, keepAliveSeconds: 30, ct);
                    connected = true;
                    break;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }

            if (!connected)
            {
                SetStatus(CrossSyncConnectionState.Reconnecting, lastError?.Message ?? "连接失败");
                try { await Task.Delay(backoffMs, ct); } catch (OperationCanceledException) { return; }
                backoffMs = Math.Min(30000, backoffMs * 2);
                continue;
            }

            backoffMs = 2000;
            try
            {
                var root = _topicRoot;
                await _mqtt.SubscribeAsync($"{root}/manifest/+", qos: 1, ct);
                await _mqtt.SubscribeAsync($"{root}/paper/+/+", qos: 1, ct);
                await _mqtt.SubscribeAsync($"{root}/live", qos: 1, ct);

                SetStatus(CrossSyncConnectionState.Connected, "实时通道已连接");
                LogActivity("已连接跨端同步通道");

                lock (_gate)
                {
                    if (CrossSyncProtocol.RunTrashAndTombstoneGc(_ledger, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _config.DeviceId))
                    {
                        SaveLedgerLocked();
                    }
                }

                await PublishAllEntriesAndManifestAsync(ct);
                await PublishLiveMessageAsync(new SyncLiveMessage
                {
                    Sv = 1,
                    Op = "sync_req",
                    Dev = cfg.DeviceId,
                    Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                }, ct);

                // Stay parked until disconnected or cancelled
                var disconnectTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void HandleDisc(string _) => disconnectTcs.TrySetResult(true);
                _mqtt.Disconnected += HandleDisc;
                try
                {
                    using var reg = ct.Register(() => disconnectTcs.TrySetCanceled(ct));
                    if (_mqtt.IsConnected)
                    {
                        await disconnectTcs.Task;
                    }
                }
                finally
                {
                    _mqtt.Disconnected -= HandleDisc;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                SetStatus(CrossSyncConnectionState.Reconnecting, ex.Message);
            }

            try { await Task.Delay(backoffMs, ct); } catch (OperationCanceledException) { return; }
            backoffMs = Math.Min(30000, backoffMs * 2);
        }
    }

    private void OnMqttDisconnected(string reason)
    {
        if (_disposed) return;
        if (ConfigSnapshot.Enabled)
        {
            SetStatus(CrossSyncConnectionState.Reconnecting, reason);
        }
    }

    private void OnMqttMessageReceived(string topic, byte[] payload, bool retain)
    {
        if (_disposed || payload.Length == 0) return;

        byte[] key;
        string root;
        string selfDev;
        lock (_gate)
        {
            if (!_config.Enabled || _aesKey.Length != 32) return;
            key = _aesKey;
            root = _topicRoot;
            selfDev = _config.DeviceId;
        }

        if (!topic.StartsWith(root + "/", StringComparison.Ordinal))
        {
            return;
        }

        var json = CrossSyncCrypto.TryDecryptJsonUtf8(payload, key);
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        var sub = topic[(root.Length + 1)..];
        try
        {
            if (sub == "live")
            {
                var live = JsonSerializer.Deserialize<SyncLiveMessage>(json, CrossSyncProtocol.JsonOptions);
                if (live != null && live.Sv >= 1 && !string.Equals(live.Dev, selfDev, StringComparison.Ordinal))
                {
                    HandleRemoteLiveMessage(live);
                }
            }
            else if (sub.StartsWith("manifest/", StringComparison.Ordinal))
            {
                var peerDev = sub["manifest/".Length..];
                if (string.Equals(peerDev, selfDev, StringComparison.Ordinal)) return;
                var manifest = JsonSerializer.Deserialize<SyncManifestMessage>(json, CrossSyncProtocol.JsonOptions);
                if (manifest != null && manifest.Sv >= 1)
                {
                    HandleRemoteManifest(manifest);
                }
            }
            else if (sub.StartsWith("paper/", StringComparison.Ordinal))
            {
                var chunk = JsonSerializer.Deserialize<SyncChunkMessage>(json, CrossSyncProtocol.JsonOptions);
                if (chunk != null && chunk.Sv >= 1 && !string.Equals(chunk.By, selfDev, StringComparison.Ordinal))
                {
                    HandleIncomingChunk(chunk);
                }
            }
        }
        catch
        {
        }
    }

    private void HandleRemoteLiveMessage(SyncLiveMessage live)
    {
        switch (live.Op)
        {
            case "paper_upsert" when live.Paper != null:
                ApplyIncomingPaperPayload(live.Paper, sourceLabel: "实时推送");
                break;

            case "tags_updated" when live.Tags != null:
                ApplyIncomingTags(live.Tags, live.TagsHlc, live.TagsBy ?? live.Dev);
                break;

            case "sync_req":
                _ = Task.Run(async () =>
                {
                    if (_mqtt.IsConnected)
                    {
                        try { await PublishManifestAsync(CancellationToken.None); } catch { }
                    }
                });
                break;

            case "need_papers" when live.PaperIds is { Count: > 0 }:
                var ids = live.PaperIds.ToList();
                _ = Task.Run(async () =>
                {
                    if (!_mqtt.IsConnected) return;
                    foreach (var id in ids)
                    {
                        SyncPaperPayload? snap = null;
                        lock (_gate)
                        {
                            if (_ledger.Entries.TryGetValue(id, out var e))
                            {
                                snap = e.Snapshot;
                            }
                        }

                        if (snap != null)
                        {
                            try { await PublishPaperAndLiveSignalAsync(snap, CancellationToken.None); } catch { }
                        }
                    }
                });
                break;
        }
    }

    private void HandleRemoteManifest(SyncManifestMessage manifest)
    {
        if (manifest.Tags is { Count: > 0 } || manifest.TagsHlc > 0)
        {
            ApplyIncomingTags(manifest.Tags ?? new List<string>(), manifest.TagsHlc, manifest.TagsBy ?? manifest.Dev);
        }

        var missingOrOlderOnLocal = new List<string>();
        var newerOnLocalToPush = new List<SyncPaperPayload>();

        lock (_gate)
        {
            foreach (var (paperId, remoteMeta) in manifest.Papers)
            {
                _ledger.ObserveHlc(remoteMeta.Hlc);
                if (!_ledger.Entries.TryGetValue(paperId, out var local) ||
                    CrossSyncProtocol.IsIncomingNewer(remoteMeta.Hlc, remoteMeta.Rev, remoteMeta.By, local.Hlc, local.Rev, local.By))
                {
                    missingOrOlderOnLocal.Add(paperId);
                }
            }

            foreach (var (paperId, local) in _ledger.Entries)
            {
                if (local.Snapshot == null) continue;
                if (!manifest.Papers.TryGetValue(paperId, out var remoteMeta) ||
                    CrossSyncProtocol.IsIncomingNewer(local.Hlc, local.Rev, local.By, remoteMeta.Hlc, remoteMeta.Rev, remoteMeta.By))
                {
                    newerOnLocalToPush.Add(local.Snapshot);
                }
            }
        }

        if (missingOrOlderOnLocal.Count > 0 || newerOnLocalToPush.Count > 0)
        {
            _ = Task.Run(async () =>
            {
                if (!_mqtt.IsConnected) return;
                try
                {
                    if (missingOrOlderOnLocal.Count > 0)
                    {
                        await PublishLiveMessageAsync(new SyncLiveMessage
                        {
                            Sv = 1,
                            Op = "need_papers",
                            Dev = ConfigSnapshot.DeviceId,
                            Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            PaperIds = missingOrOlderOnLocal
                        }, CancellationToken.None);
                    }

                    foreach (var snap in newerOnLocalToPush)
                    {
                        await PublishPaperAndLiveSignalAsync(snap, CancellationToken.None);
                    }
                }
                catch
                {
                }
            });
        }
    }

    private void HandleIncomingChunk(SyncChunkMessage chunk)
    {
        if (string.IsNullOrWhiteSpace(chunk.Id) || chunk.Total <= 0 || chunk.Index < 0 || chunk.Index >= chunk.Total)
        {
            return;
        }

        if (chunk.Total == 1)
        {
            var single = CrossSyncProtocol.TryReassembleChunks([chunk]);
            if (single != null)
            {
                ApplyIncomingPaperPayload(single, sourceLabel: "云端同步");
            }
            return;
        }

        var bucketKey = $"{chunk.Id}|{chunk.Hlc}|{chunk.Rev}|{chunk.Hash}";
        var bucket = _incomingChunks.GetOrAdd(bucketKey, _ => new ChunkAssemblyBucket(chunk.Total));
        SyncPaperPayload? completed = null;
        lock (bucket)
        {
            bucket.Chunks[chunk.Index] = chunk;
            if (bucket.Chunks.Count == bucket.Total)
            {
                var ordered = new SyncChunkMessage[bucket.Total];
                var allPresent = true;
                for (var i = 0; i < bucket.Total; i++)
                {
                    if (!bucket.Chunks.TryGetValue(i, out var c))
                    {
                        allPresent = false;
                        break;
                    }
                    ordered[i] = c;
                }

                if (allPresent)
                {
                    completed = CrossSyncProtocol.TryReassembleChunks(ordered);
                }
            }
        }

        if (completed != null)
        {
            _incomingChunks.TryRemove(bucketKey, out _);
            ApplyIncomingPaperPayload(completed, sourceLabel: "分片同步");
        }
    }

    private void ApplyIncomingPaperPayload(SyncPaperPayload incoming, string sourceLabel)
    {
        if (string.IsNullOrWhiteSpace(incoming.Id))
        {
            return;
        }

        RemoteSyncChanges? toDispatch = null;
        var state = SyncPaperStates.Normalize(incoming.State);
        incoming.State = state;

        lock (_gate)
        {
            _ledger.ObserveHlc(incoming.Hlc);
            if (_ledger.Entries.TryGetValue(incoming.Id, out var current))
            {
                if (!CrossSyncProtocol.IsIncomingNewer(
                        incoming.Hlc, incoming.Rev, incoming.By,
                        current.Hlc, current.Rev, current.By))
                {
                    return; // Stale or duplicate — reject strictly (anti-zombie).
                }
            }

            var hash = CrossSyncProtocol.ComputeContentHash(incoming);
            _ledger.Entries[incoming.Id] = new SyncPaperLedgerEntry
            {
                Id = incoming.Id,
                Hlc = incoming.Hlc,
                Rev = incoming.Rev,
                By = incoming.By ?? "",
                State = state,
                TrashedAt = incoming.TrashedAt,
                PurgedAt = incoming.PurgedAt,
                Order = incoming.Order,
                PcVisible = incoming.PcVisible,
                ContentHash = hash,
                PublishedChunks = current?.PublishedChunks ?? 1,
                Snapshot = incoming
            };
            SaveLedgerLocked();

            toDispatch = state == SyncPaperStates.Active
                ? new RemoteSyncChanges([incoming], Array.Empty<string>(), null)
                : new RemoteSyncChanges(Array.Empty<SyncPaperPayload>(), [incoming.Id], null);
        }

        LedgerChanged?.Invoke();
        var titleHint = PaperTitles.CleanCustomTitle(incoming.Title);
        if (string.IsNullOrEmpty(titleHint)) titleHint = incoming.Id[..Math.Min(6, incoming.Id.Length)];
        LogActivity(state == SyncPaperStates.Active
            ? $"收到手机端更新（{sourceLabel}）：{titleHint}"
            : $"收到手机端移入回收站：{titleHint}");

        if (toDispatch != null)
        {
            RemoteChangesReceived?.Invoke(toDispatch);
        }
    }

    private void ApplyIncomingTags(List<string> remoteTags, long remoteHlc, string remoteBy)
    {
        if (remoteHlc <= 0) return;

        List<string>? accepted = null;
        lock (_gate)
        {
            _ledger.ObserveHlc(remoteHlc);
            if (remoteHlc > _ledger.TagsHlc ||
                (remoteHlc == _ledger.TagsHlc && string.CompareOrdinal(remoteBy, _ledger.TagsBy) > 0))
            {
                var cleaned = remoteTags
                    .Select(PaperTitles.CleanTag)
                    .Where(t => !string.IsNullOrEmpty(t))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                _ledger.SavedTags = cleaned;
                _ledger.TagsHlc = remoteHlc;
                _ledger.TagsBy = remoteBy;
                SaveLedgerLocked();
                accepted = cleaned;
            }
        }

        if (accepted != null)
        {
            RemoteChangesReceived?.Invoke(new RemoteSyncChanges(Array.Empty<SyncPaperPayload>(), Array.Empty<string>(), accepted));
        }
    }

    private void ReconcileLocalStateLocked(
        AppState state,
        out List<SyncPaperPayload> changedPapers,
        out bool tagsChanged)
    {
        changedPapers = new List<SyncPaperPayload>();
        tagsChanged = false;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ledgerModified = false;

        // Reconcile saved tags
        var localTags = state.SavedPaperTags
            .Select(PaperTitles.CleanTag)
            .Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (!localTags.SequenceEqual(_ledger.SavedTags, StringComparer.Ordinal))
        {
            _ledger.SavedTags = localTags;
            _ledger.TagsHlc = _ledger.NextHlc(nowMs);
            _ledger.TagsBy = _config.DeviceId;
            tagsChanged = true;
            ledgerModified = true;
        }

        // Reconcile papers by content hash
        for (var i = 0; i < state.Papers.Count; i++)
        {
            var paper = state.Papers[i];
            var hasExisting = _ledger.Entries.TryGetValue(paper.Id, out var existing);
            var candidate = CrossSyncProtocol.FromPaperData(
                paper,
                order: i,
                hlc: hasExisting ? existing!.Hlc : 0,
                rev: hasExisting ? existing!.Rev : 0,
                deviceId: _config.DeviceId);
            var hash = CrossSyncProtocol.ComputeContentHash(candidate);

            if (!hasExisting || existing!.State != SyncPaperStates.Active || !string.Equals(existing.ContentHash, hash, StringComparison.Ordinal))
            {
                var hlc = _ledger.NextHlc(nowMs);
                var rev = hasExisting ? existing!.Rev + 1 : 1;
                candidate.Hlc = hlc;
                candidate.Rev = rev;
                candidate.By = _config.DeviceId;

                _ledger.Entries[paper.Id] = new SyncPaperLedgerEntry
                {
                    Id = paper.Id,
                    Hlc = hlc,
                    Rev = rev,
                    By = _config.DeviceId,
                    State = SyncPaperStates.Active,
                    TrashedAt = 0,
                    PurgedAt = 0,
                    Order = i,
                    PcVisible = paper.IsVisible,
                    ContentHash = hash,
                    PublishedChunks = hasExisting ? existing!.PublishedChunks : 0,
                    Snapshot = candidate
                };
                changedPapers.Add(candidate);
                ledgerModified = true;
            }
        }

        if (ledgerModified)
        {
            SaveLedgerLocked();
        }
    }

    private async Task PublishAllEntriesAndManifestAsync(CancellationToken ct)
    {
        List<SyncPaperPayload> snapshots;
        lock (_gate)
        {
            snapshots = _ledger.Entries.Values
                .Where(e => e.Snapshot != null)
                .Select(e => e.Snapshot!)
                .ToList();
        }

        foreach (var snap in snapshots)
        {
            if (ct.IsCancellationRequested || !_mqtt.IsConnected) return;
            await PublishPaperChunksRetainedAsync(snap, ct, clearExcessChunksUpTo: 0);
        }

        await PublishManifestAsync(ct);
    }

    private async Task PublishPaperAndLiveSignalAsync(SyncPaperPayload paper, CancellationToken ct, int clearExcessChunksUpTo = 0)
    {
        var chunkCount = await PublishPaperChunksRetainedAsync(paper, ct, clearExcessChunksUpTo);
        if (chunkCount == 1)
        {
            await PublishLiveMessageAsync(new SyncLiveMessage
            {
                Sv = 1,
                Op = "paper_upsert",
                Dev = ConfigSnapshot.DeviceId,
                Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PaperId = paper.Id,
                Paper = paper
            }, ct);
        }
        else
        {
            await PublishLiveMessageAsync(new SyncLiveMessage
            {
                Sv = 1,
                Op = "paper_chunks_ready",
                Dev = ConfigSnapshot.DeviceId,
                Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PaperId = paper.Id
            }, ct);
        }
    }

    private async Task<int> PublishPaperChunksRetainedAsync(SyncPaperPayload paper, CancellationToken ct, int clearExcessChunksUpTo)
    {
        byte[] key;
        string root;
        int prevPublished;
        lock (_gate)
        {
            key = _aesKey;
            root = _topicRoot;
            prevPublished = _ledger.Entries.TryGetValue(paper.Id, out var e) ? e.PublishedChunks : 0;
        }

        var chunks = CrossSyncProtocol.SplitIntoChunks(paper);
        for (var i = 0; i < chunks.Count; i++)
        {
            var json = JsonSerializer.Serialize(chunks[i], CrossSyncProtocol.JsonOptions);
            var encrypted = CrossSyncCrypto.EncryptJsonUtf8(json, key);
            await _mqtt.PublishAsync($"{root}/paper/{paper.Id}/{i}", encrypted, retain: true, qos: 1, ct);
            if (chunks.Count > 1 && i + 1 < chunks.Count)
            {
                await Task.Delay(35, ct);
            }
        }

        var maxToClear = Math.Max(prevPublished, clearExcessChunksUpTo);
        for (var stale = chunks.Count; stale < maxToClear; stale++)
        {
            await _mqtt.PublishAsync($"{root}/paper/{paper.Id}/{stale}", Array.Empty<byte>(), retain: true, qos: 1, ct);
        }

        lock (_gate)
        {
            if (_ledger.Entries.TryGetValue(paper.Id, out var e) && e.PublishedChunks != chunks.Count)
            {
                e.PublishedChunks = chunks.Count;
                SaveLedgerLocked();
            }
        }

        return chunks.Count;
    }

    private async Task PublishManifestAsync(CancellationToken ct)
    {
        SyncManifestMessage manifest;
        byte[] key;
        string root;
        lock (_gate)
        {
            key = _aesKey;
            root = _topicRoot;
            manifest = new SyncManifestMessage
            {
                Sv = 1,
                Dev = _config.DeviceId,
                DevName = _config.DeviceName,
                Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Tags = _ledger.SavedTags.ToList(),
                TagsHlc = _ledger.TagsHlc,
                TagsBy = _ledger.TagsBy
            };

            foreach (var (id, entry) in _ledger.Entries)
            {
                manifest.Papers[id] = new SyncManifestPaperMeta
                {
                    Hlc = entry.Hlc,
                    Rev = entry.Rev,
                    By = entry.By,
                    State = entry.State,
                    Order = entry.Order,
                    Chunks = Math.Max(1, entry.PublishedChunks),
                    Hash = entry.ContentHash,
                    PcVisible = entry.PcVisible
                };
            }
        }

        var json = JsonSerializer.Serialize(manifest, CrossSyncProtocol.JsonOptions);
        var encrypted = CrossSyncCrypto.EncryptJsonUtf8(json, key);
        await _mqtt.PublishAsync($"{root}/manifest/{manifest.Dev}", encrypted, retain: true, qos: 1, ct);
    }

    private async Task PublishLiveMessageAsync(SyncLiveMessage msg, CancellationToken ct)
    {
        byte[] key;
        string root;
        lock (_gate)
        {
            key = _aesKey;
            root = _topicRoot;
        }

        var json = JsonSerializer.Serialize(msg, CrossSyncProtocol.JsonOptions);
        var encrypted = CrossSyncCrypto.EncryptJsonUtf8(json, key);
        await _mqtt.PublishAsync($"{root}/live", encrypted, retain: false, qos: 1, ct);
    }

    private void LoadConfigAndLedger()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(_configPath))
                {
                    var text = File.ReadAllText(_configPath, Encoding.UTF8);
                    _config = JsonSerializer.Deserialize<SyncConfig>(text, PrettyJsonOptions) ?? new SyncConfig();
                }
            }
            catch
            {
                _config = new SyncConfig();
            }
            _config.EnsureInitialized();

            try
            {
                if (File.Exists(_ledgerPath))
                {
                    var text = File.ReadAllText(_ledgerPath, Encoding.UTF8);
                    _ledger = JsonSerializer.Deserialize<SyncLedger>(text, PrettyJsonOptions) ?? new SyncLedger();
                }
            }
            catch
            {
                _ledger = new SyncLedger();
            }
            _ledger.Entries ??= new Dictionary<string, SyncPaperLedgerEntry>(StringComparer.Ordinal);
            _ledger.SavedTags ??= new List<string>();
        }
    }

    private void SaveConfigLocked()
    {
        WriteJsonAtomic(_configPath, _config);
    }

    private void SaveLedgerLocked()
    {
        WriteJsonAtomic(_ledgerPath, _ledger);
    }

    private static void WriteJsonAtomic<T>(string targetPath, T value)
    {
        try
        {
            var dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(value, PrettyJsonOptions);
            var tmp = targetPath + $".{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, json, Utf8NoBom);
            File.Move(tmp, targetPath, overwrite: true);
        }
        catch
        {
        }
    }

    private void SetStatus(CrossSyncConnectionState state, string detail)
    {
        lock (_gate)
        {
            SetStatusLocked(state, detail);
        }

        StatusChanged?.Invoke(state, detail);
    }

    private void SetStatusLocked(CrossSyncConnectionState state, string detail)
    {
        _connectionState = state;
        _statusDetail = detail ?? "";
    }

    private void LogActivity(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        lock (_gate)
        {
            _activityLog.Insert(0, line);
            if (_activityLog.Count > 24)
            {
                _activityLog.RemoveRange(24, _activityLog.Count - 24);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopConnectionLoop();
        _mqtt.MessageReceived -= OnMqttMessageReceived;
        _mqtt.Disconnected -= OnMqttDisconnected;
        _mqtt.Dispose();
    }

    private sealed class ChunkAssemblyBucket(int total)
    {
        public int Total { get; } = total;
        public Dictionary<int, SyncChunkMessage> Chunks { get; } = new();
    }
}
