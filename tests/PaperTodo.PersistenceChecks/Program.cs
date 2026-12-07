using System.IO;
using System.IO.Compression;
using System.Text.Json;
using PaperTodo;
using PaperTodo.Sync;

var checks = new (string Name, Action Run)[]
{
    ("primary-save-faults-keep-a-loadable-generation", PrimarySaveFaultsKeepALoadableGeneration),
    ("backup-refresh-fault-keeps-old-backup", BackupRefreshFaultKeepsOldBackup),
    ("corrupt-primary-never-refreshes-backup", CorruptPrimaryNeverRefreshesBackup),
    ("older-save-version-cannot-overwrite-newer", OlderSaveVersionCannotOverwriteNewer),
    ("backup-recovery-is-preserved-until-normal-save", BackupRecoveryIsPreservedUntilNormalSave),
    ("temp-validator-failure-keeps-old-target", TempValidatorFailureKeepsOldTarget),
    ("flush-failure-keeps-old-target", FlushFailureKeepsOldTarget),
    ("replace-retries-transient-sharing-failures", ReplaceRetriesTransientSharingFailures),
    ("deep-capsule-expanded-primary-monitor-preserved", DeepCapsuleExpandedPrimaryMonitorPreserved),
    ("paper-tags-and-saved-library-round-trip", PaperTagsAndSavedLibraryRoundTrip),
    ("large-note-capacity-and-long-lines-round-trip", LargeNoteCapacityAndLongLinesRoundTrip),
    ("note-in-paper-search-matching-and-navigation", NoteInPaperSearchMatchingAndNavigation),
    ("fullscreen-conceal-migration-and-explicit-avoid-round-trip", FullscreenConcealMigrationAndExplicitAvoidRoundTrip),
    ("motion-level-and-legacy-animation-sync-round-trip", MotionLevelAndLegacyAnimationSyncRoundTrip),
    ("startup-command-isolated-data-dir-parsing", StartupCommandIsolatedDataDirParsing),
    ("edge-capsule-overflow-queue-scroll-clipping", EdgeCapsuleOverflowQueueScrollClipping),
    ("empty-capsule-visual-mode-round-trip", EmptyCapsuleVisualModeRoundTrip),
    ("tiered-backup-creates-and-respects-age-tiers", TieredBackupCreatesAndRespectsAgeTiers),
    ("paper-exporter-markdown-html-and-batch-zip", PaperExporterMarkdownHtmlAndBatchZip),
    ("cross-sync-crypto-and-large-note-chunking", CrossSyncCryptoAndLargeNoteChunking),
    ("cross-sync-hlc-anti-zombie-and-trash-gc", CrossSyncHlcAntiZombieAndTrashGc),
    ("qr-code-matrix-encodes-pairing-uri", QrCodeMatrixEncodesPairingUri)
};

var failed = 0;
foreach (var check in checks)
{
    try
    {
        check.Run();
        Console.WriteLine($"PASS {check.Name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine($"FAIL {check.Name}: {ex}");
    }
}

if (failed != 0)
{
    Console.Error.WriteLine($"Persistence checks failed: {failed}/{checks.Length}");
    return 1;
}

Console.WriteLine($"Persistence checks passed: {checks.Length}/{checks.Length}");
return 0;

static void PrimarySaveFaultsKeepALoadableGeneration()
{
    var stages = new[]
    {
        DurableAtomicWriteStage.BeforeTempOpen,
        DurableAtomicWriteStage.AfterTempWrite,
        DurableAtomicWriteStage.AfterFlush,
        DurableAtomicWriteStage.BeforeReplace
    };

    foreach (var stage in stages)
    {
        using var scope = new TempDirectory();
        var seed = NewStore(scope.Path, DurableAtomicFileWriter.Shared);
        seed.SaveJsonSync(seed.SerializeState(NewState("light")), version: 1);
        Assert(seed.TryRefreshBackupFromPrimary(), $"seed backup failed for {stage}");

        var failingWriter = new DurableAtomicFileWriter((current, _) =>
        {
            if (current == stage)
            {
                throw new IOException($"Injected failure at {stage}");
            }
        });
        var store = NewStore(scope.Path, failingWriter);
        var nextJson = store.SerializeState(NewState("dark"));

        AssertThrows<IOException>(
            () => store.SaveJsonSync(nextJson, version: 2),
            $"save should fail at {stage}");

        var recovered = NewStore(scope.Path, DurableAtomicFileWriter.Shared).Load();
        Assert(recovered.Theme == "light", $"old generation was not recoverable after {stage}");
    }
}

static void BackupRefreshFaultKeepsOldBackup()
{
    using var scope = new TempDirectory();
    var seed = NewStore(scope.Path, DurableAtomicFileWriter.Shared);
    seed.SaveJsonSync(seed.SerializeState(NewState("light")), version: 1);
    Assert(seed.TryRefreshBackupFromPrimary(), "initial backup refresh failed");
    seed.SaveJsonSync(seed.SerializeState(NewState("dark")), version: 2);

    var failingWriter = new DurableAtomicFileWriter((stage, target) =>
    {
        if (stage == DurableAtomicWriteStage.BeforeReplace &&
            target.EndsWith("data.backup.json", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("Injected backup replace failure");
        }
    });

    var store = NewStore(scope.Path, failingWriter);
    Assert(!store.TryRefreshBackupFromPrimary(), "failed backup refresh unexpectedly succeeded");
    Assert(ReadTheme(store.BackupPath) == "light", "old backup was overwritten on failed refresh");
}

static void CorruptPrimaryNeverRefreshesBackup()
{
    using var scope = new TempDirectory();
    var store = NewStore(scope.Path, DurableAtomicFileWriter.Shared);
    store.SaveJsonSync(store.SerializeState(NewState("light")), version: 1);
    Assert(store.TryRefreshBackupFromPrimary(), "initial backup refresh failed");

    File.WriteAllBytes(store.FilePath, Enumerable.Repeat((byte)0, 4096).ToArray());
    Assert(!store.TryRefreshBackupFromPrimary(), "corrupt primary was accepted for backup refresh");
    Assert(ReadTheme(store.BackupPath) == "light", "healthy backup changed after corrupt primary");
}

static void OlderSaveVersionCannotOverwriteNewer()
{
    using var scope = new TempDirectory();
    var store = NewStore(scope.Path, DurableAtomicFileWriter.Shared);
    store.SaveJsonSync(store.SerializeState(NewState("dark")), version: 2);
    store.SaveJsonSync(store.SerializeState(NewState("light")), version: 1);

    Assert(NewStore(scope.Path, DurableAtomicFileWriter.Shared).Load().Theme == "dark",
        "older save version overwrote the newer state");
}

static void BackupRecoveryIsPreservedUntilNormalSave()
{
    using var scope = new TempDirectory();
    var seed = NewStore(scope.Path, DurableAtomicFileWriter.Shared);
    seed.SaveJsonSync(seed.SerializeState(NewState("light")), version: 1);
    Assert(seed.TryRefreshBackupFromPrimary(), "initial backup refresh failed");

    File.WriteAllText(seed.FilePath, "not-json");
    var recoveredStore = NewStore(scope.Path, DurableAtomicFileWriter.Shared);
    Assert(recoveredStore.Load().Theme == "light", "backup recovery did not load");
    Assert(!recoveredStore.TryRefreshBackupFromPrimary(),
        "backup used for recovery was allowed to refresh immediately");
    Assert(ReadTheme(recoveredStore.BackupPath) == "light", "recovery backup was changed");
}

static void TempValidatorFailureKeepsOldTarget()
{
    using var scope = new TempDirectory();
    var target = Path.Combine(scope.Path, "state.json");
    File.WriteAllText(target, "old");

    var writer = new DurableAtomicFileWriter();
    AssertThrows<InvalidDataException>(
        () => writer.Write(target, "new"u8.ToArray(), _ => false),
        "validator failure should reject the temp file");

    Assert(File.ReadAllText(target) == "old", "validator failure replaced the old target");
}

static void FlushFailureKeepsOldTarget()
{
    using var scope = new TempDirectory();
    var target = Path.Combine(scope.Path, "state.json");
    File.WriteAllText(target, "old");

    var operations = new TestFileOperations
    {
        FlushFailure = new IOException("Injected flush failure")
    };
    var writer = new DurableAtomicFileWriter(fileOperations: operations);

    AssertThrows<IOException>(
        () => writer.Write(target, "new"u8.ToArray()),
        "flush failure should fail the write");
    Assert(File.ReadAllText(target) == "old", "flush failure replaced the old target");
    Assert(operations.ReplaceCount == 0, "replace ran after flush failure");
}

static void ReplaceRetriesTransientSharingFailures()
{
    using var scope = new TempDirectory();
    var target = Path.Combine(scope.Path, "state.json");
    File.WriteAllText(target, "old");

    var operations = new TestFileOperations
    {
        ReplaceFailuresRemaining = 2
    };
    var writer = new DurableAtomicFileWriter(fileOperations: operations);
    writer.Write(target, "new"u8.ToArray());

    Assert(File.ReadAllText(target) == "new", "successful retry did not commit new content");
    Assert(operations.ReplaceCount == 3, $"expected 3 replace attempts, got {operations.ReplaceCount}");
    Assert(operations.DelayCount == 2, $"expected 2 retry delays, got {operations.DelayCount}");
}

static void DeepCapsuleExpandedPrimaryMonitorPreserved()
{
    using var scope = new TempDirectory();
    var store = NewStore(scope.Path, DurableAtomicFileWriter.Shared);
    var state = NewState("light");
    state.Papers.Add(new PaperData
    {
        Id = "paper-1",
        Type = PaperTypes.Note,
        CapsuleSide = DeepCapsuleSides.Right,
        CapsuleMonitorDeviceName = @"\\.\DISPLAY99",
        DeepCapsuleExpandedX = 240,
        DeepCapsuleExpandedY = 180,
        DeepCapsuleExpandedWidth = 360,
        DeepCapsuleExpandedHeight = 360,
        DeepCapsuleExpandedSide = DeepCapsuleSides.Right,
        DeepCapsuleExpandedMonitorDeviceName = ""
    });
    store.SaveJsonSync(store.SerializeState(state), version: 1);

    var loaded = NewStore(scope.Path, DurableAtomicFileWriter.Shared).Load();
    Assert(loaded.Papers.Count == 1, "expected 1 paper");
    Assert(loaded.Papers[0].DeepCapsuleExpandedMonitorDeviceName == "",
        $"expected primary monitor '' to be preserved, got '{loaded.Papers[0].DeepCapsuleExpandedMonitorDeviceName}'");
}

static void PaperTagsAndSavedLibraryRoundTrip()
{
    using var scope = new TempDirectory();
    var store = NewStore(scope.Path, DurableAtomicFileWriter.Shared);
    var fresh = store.Load();
    Assert(fresh.SavedPaperTagsInitialized, "expected fresh state to initialize saved tags");
    Assert(fresh.SavedPaperTags.Contains("待发"), "expected default '待发' tag in fresh state");

    fresh.SavedPaperTags.Add("急件");
    fresh.Papers.Add(new PaperData
    {
        Id = "paper-tagged",
        Type = PaperTypes.Note,
        Title = "gemini 1",
        Tag = "待发"
    });
    store.SaveJsonSync(store.SerializeState(fresh), version: 1);

    var reloaded = NewStore(scope.Path, DurableAtomicFileWriter.Shared).Load();
    Assert(reloaded.Papers.Count == 1, "expected 1 paper after reload");
    Assert(reloaded.Papers[0].Tag == "待发", $"expected paper tag '待发', got '{reloaded.Papers[0].Tag}'");
    Assert(reloaded.SavedPaperTags.Contains("待发") && reloaded.SavedPaperTags.Contains("急件"),
        "expected both '待发' and '急件' in saved tags after reload");
}

static void LargeNoteCapacityAndLongLinesRoundTrip()
{
    Assert(MarkdownTextBox.DefaultNoteMaxLength == 5_000_000,
        $"expected DefaultNoteMaxLength == 5_000_000, got {MarkdownTextBox.DefaultNoteMaxLength}");
    Assert(MarkdownTextBox.MaxSafePasteLength == 5_000_000,
        $"expected MaxSafePasteLength == 5_000_000, got {MarkdownTextBox.MaxSafePasteLength}");
    Assert(MarkdownTextBox.MaxSafePasteLineLength == 500_000,
        $"expected MaxSafePasteLineLength == 500_000, got {MarkdownTextBox.MaxSafePasteLineLength}");

    var longSingleLine = new string('x', 25_000) + "-锚点-" + new string('y', 5_000);
    var sb = new System.Text.StringBuilder(270_000);
    sb.Append("# 超长笔记容量与长单行测试\n");
    sb.Append(longSingleLine).Append('\n');
    while (sb.Length < 260_000)
    {
        sb.Append("- 段落测试内容 PaperTodo Long Note Performance Check 0123456789\n");
    }

    var largeContent = sb.ToString();
    Assert(!MarkdownImageReferences.Enumerate(largeContent).Any(),
        "expected zero internal image references on plain large markdown note");

    var contentWithImage = largeContent + "![image|100%](i:1024)\n```\n![image|100%](i:2048)\n```";
    var refs = MarkdownImageReferences.Enumerate(contentWithImage).ToArray();
    Assert(refs.Length == 1 && refs[0].ImageId == "1024",
        $"expected 1 non-fenced image reference, got {refs.Length}");

    using var scope = new TempDirectory();
    var store = NewStore(scope.Path, DurableAtomicFileWriter.Shared);
    var state = NewState("light");
    state.Papers.Add(new PaperData
    {
        Id = "paper-large-note",
        Type = PaperTypes.Note,
        Title = "超长笔记",
        Content = largeContent
    });
    store.SaveJsonSync(store.SerializeState(state), version: 1);

    var reloaded = NewStore(scope.Path, DurableAtomicFileWriter.Shared).Load();
    Assert(reloaded.Papers.Count == 1, "expected 1 paper after large note reload");
    Assert(reloaded.Papers[0].Content.Length == largeContent.Length,
        $"expected length {largeContent.Length}, got {reloaded.Papers[0].Content.Length}");
    Assert(reloaded.Papers[0].Content == largeContent,
        "reloaded large note content did not match original exactly");
}

static void NoteInPaperSearchMatchingAndNavigation()
{
    const string sample = "PaperTodo 笔记搜索\npapertodo 支持 Ctrl+F\naaaa\n末尾 PaperTodo";

    var insensitive = MarkdownTextBox.FindSearchMatchOffsets(sample, "papertodo", matchCase: false);
    Assert(insensitive.Length == 3, $"expected 3 case-insensitive matches, got {insensitive.Length}");
    Assert(insensitive[0] == 0, $"expected first match at 0, got {insensitive[0]}");

    var sensitive = MarkdownTextBox.FindSearchMatchOffsets(sample, "PaperTodo", matchCase: true);
    Assert(sensitive.Length == 2, $"expected 2 case-sensitive matches, got {sensitive.Length}");
    Assert(sensitive[0] == 0 && sensitive[1] == sample.LastIndexOf("PaperTodo", StringComparison.Ordinal),
        "unexpected case-sensitive match offsets");

    var cjk = MarkdownTextBox.FindSearchMatchOffsets(sample, "笔记搜索", matchCase: false);
    Assert(cjk.Length == 1 && sample.Substring(cjk[0], 4) == "笔记搜索",
        "failed to match CJK substring");

    var nonOverlapping = MarkdownTextBox.FindSearchMatchOffsets("aaaa", "aa", matchCase: false);
    Assert(nonOverlapping.Length == 2 && nonOverlapping[0] == 0 && nonOverlapping[1] == 2,
        "expected non-overlapping match advancement");

    Assert(MarkdownTextBox.FindSearchMatchOffsets(sample, "", matchCase: false).Length == 0,
        "empty query must return 0 matches");
    Assert(MarkdownTextBox.FindSearchMatchOffsets(sample, "不存在的词", matchCase: false).Length == 0,
        "missing query must return 0 matches");

    Assert(MarkdownTextBox.FindNearestSearchMatchIndex(insensitive, anchorOffset: 0, forward: true) == 0,
        "anchor on exact match should select index 0");
    Assert(MarkdownTextBox.FindNearestSearchMatchIndex(insensitive, anchorOffset: 5, forward: true) == 1,
        "forward from offset 5 should select index 1");
    Assert(MarkdownTextBox.FindNearestSearchMatchIndex(insensitive, anchorOffset: sample.Length, forward: true) == 0,
        "forward past last match should wrap to index 0");
    Assert(MarkdownTextBox.FindNearestSearchMatchIndex(insensitive, anchorOffset: 5, forward: false) == 0,
        "backward from offset 5 should select index 0");
    Assert(MarkdownTextBox.FindNearestSearchMatchIndex(Array.Empty<int>(), anchorOffset: 0, forward: true) == -1,
        "empty matches should return -1");

    Exception? staFailure = null;
    var staThread = new Thread(() =>
    {
        try
        {
            var box = new MarkdownTextBox
            {
                Width = 320,
                Height = 240,
                MaxLength = MarkdownTextBox.DefaultNoteMaxLength
            };
            Assert(box.IsDocumentBlank(), "fresh MarkdownTextBox should report IsDocumentBlank() == true");

            var megaLine = "**bold** " + new string('m', 12_000) + " [link](https://example.com) 命中词";
            var editorSample = $"# 标题\n\n```csharp\nvar code = \"命中词\";\n```\n\n{megaLine}\n尾部命中词";
            box.Text = editorSample;
            Assert(!box.IsDocumentBlank(), "populated MarkdownTextBox should report IsDocumentBlank() == false");
            Assert(box.DocumentTextLength == editorSample.Length, "DocumentTextLength mismatch");

            box.Measure(new System.Windows.Size(320, 240));
            box.Arrange(new System.Windows.Rect(0, 0, 320, 240));
            box.UpdateLayout();

            var matches = MarkdownTextBox.FindSearchMatchOffsets(box.Text, "命中词", matchCase: false);
            Assert(matches.Length == 3, $"expected 3 matches in editor document, got {matches.Length}");

            box.SetPreviewMode(true);
            box.SetSearchHighlights(matches, "命中词".Length, activeMatchIndex: 1);
            box.ScrollToSearchMatch(matches[1], "命中词".Length, selectInEditor: false);
            box.UpdateLayout();
            Assert(box.SelectionLength == 0, "preview search navigation should not leave editor selection");

            box.SetPreviewMode(false);
            box.SetActiveSearchMatchIndex(2);
            box.ScrollToSearchMatch(matches[2], "命中词".Length, selectInEditor: true);
            box.UpdateLayout();
            Assert(box.SelectionStart == matches[2] && box.SelectionLength == "命中词".Length,
                "editor search navigation should select active match");

            box.ClearSearchHighlights();
            box.UpdateLayout();
        }
        catch (Exception ex)
        {
            staFailure = ex;
        }
    });
    staThread.SetApartmentState(ApartmentState.STA);
    staThread.Start();
    staThread.Join();
    if (staFailure != null)
    {
        throw new InvalidOperationException("STA MarkdownTextBox check failed", staFailure);
    }
}

static StateStore NewStore(string directory, IDurableAtomicFileWriter writer) =>
    new(directory, writer);

static void FullscreenConcealMigrationAndExplicitAvoidRoundTrip()
{
    using var scope = new TempDirectory();
    var store = NewStore(scope.Path, DurableAtomicFileWriter.Shared);

    // 1. Legacy v3.40 config ("avoid" with FullscreenConcealMigratedV1 missing/false) migrates once to "conceal".
    File.WriteAllText(
        store.FilePath,
        """
        {
          "papers": [],
          "fullscreenTopmostMode": "avoid"
        }
        """);
    var migrated = store.Load();
    Assert(
        migrated.FullscreenTopmostMode == FullscreenTopmostModes.Conceal,
        $"expected legacy avoid to migrate to conceal, got '{migrated.FullscreenTopmostMode}'");
    Assert(migrated.FullscreenConcealMigratedV1, "expected FullscreenConcealMigratedV1 to be set after migration");
    Assert(migrated.FullscreenTaskbarGuard, "expected FullscreenTaskbarGuard default true");
    Assert(
        migrated.FullscreenStripIdleOpacity == FullscreenStripOpacities.Default,
        $"expected default strip opacity {FullscreenStripOpacities.Default}, got {migrated.FullscreenStripIdleOpacity}");

    // 2. Explicit user switch back to "avoid" AFTER migration must stay "avoid".
    migrated.FullscreenTopmostMode = FullscreenTopmostModes.Avoid;
    migrated.FullscreenStripIdleOpacity = 0;
    store.SaveJsonSync(store.SerializeState(migrated), version: 1);
    var reloadedAvoid = store.Load();
    Assert(
        reloadedAvoid.FullscreenTopmostMode == FullscreenTopmostModes.Avoid,
        $"expected explicit avoid to persist after migration, got '{reloadedAvoid.FullscreenTopmostMode}'");
    Assert(reloadedAvoid.FullscreenStripIdleOpacity == 0, "expected 0% invisible strip opacity to round-trip");

    // 3. Legacy "stayOnTop" before migration must remain "stayOnTop" (never overwritten).
    using var scopeStay = new TempDirectory();
    var storeStay = NewStore(scopeStay.Path, DurableAtomicFileWriter.Shared);
    File.WriteAllText(
        storeStay.FilePath,
        """
        {
          "papers": [],
          "fullscreenTopmostMode": "stayOnTop"
        }
        """);
    var loadedStay = storeStay.Load();
    Assert(
        loadedStay.FullscreenTopmostMode == FullscreenTopmostModes.StayOnTop,
        $"expected stayOnTop to be preserved, got '{loadedStay.FullscreenTopmostMode}'");
    Assert(loadedStay.FullscreenConcealMigratedV1, "expected migration flag set after stayOnTop load");
}

static void MotionLevelAndLegacyAnimationSyncRoundTrip()
{
    using var scope = new TempDirectory();
    var store = NewStore(scope.Path, DurableAtomicFileWriter.Shared);

    // Legacy EnableAnimations = false without MotionLevel maps cleanly to "off".
    File.WriteAllText(
        store.FilePath,
        """
        {
          "papers": [],
          "enableAnimations": false
        }
        """);
    var loadedOff = store.Load();
    Assert(loadedOff.MotionLevel == MotionLevels.Off, $"expected off, got '{loadedOff.MotionLevel}'");
    Assert(!loadedOff.EnableAnimations, "expected EnableAnimations false when off");

    // Setting Rich / Subtle round-trips and keeps EnableAnimations = true.
    loadedOff.MotionLevel = MotionLevels.Rich;
    loadedOff.EnableAnimations = MotionLevels.ToEnableAnimations(loadedOff.MotionLevel);
    store.SaveJsonSync(store.SerializeState(loadedOff), version: 1);

    var loadedRich = store.Load();
    Assert(loadedRich.MotionLevel == MotionLevels.Rich, $"expected rich, got '{loadedRich.MotionLevel}'");
    Assert(loadedRich.EnableAnimations, "expected EnableAnimations true for rich");
}

static void StartupCommandIsolatedDataDirParsing()
{
    var inlineCmd = StartupCommand.Parse(["--isolated-data-dir=C:\\Temp\\PaperTodoSandbox", "--show"]);
    Assert(inlineCmd.Kind == StartupCommandKind.Show, "expected Show command");
    Assert(
        inlineCmd.IsolatedDataDirectory == "C:\\Temp\\PaperTodoSandbox",
        $"unexpected inline isolated dir '{inlineCmd.IsolatedDataDirectory}'");

    var separateCmd = StartupCommand.Parse(["--isolated-data-dir", "C:\\Temp\\PaperTodoSandbox2", "--exit"]);
    Assert(separateCmd.Kind == StartupCommandKind.Exit, "expected Exit command");
    Assert(
        separateCmd.IsolatedDataDirectory == "C:\\Temp\\PaperTodoSandbox2",
        $"unexpected separate isolated dir '{separateCmd.IsolatedDataDirectory}'");
}

static void EdgeCapsuleOverflowQueueScrollClipping()
{
    var area = new System.Windows.Rect(0, 0, 1707, 1019);

    // 5 capsules + 1 master easily fit without scrolling.
    var noScrollMax = EdgeCapsuleLayout.MaxScrollOffsetDip(area, EdgeCapsuleLayout.StartTopMargin, slotCount: 6, visualOffset: 1);
    Assert(noScrollMax == 0, $"expected 0 max scroll for 6 slots, got {noScrollMax}");

    // 22 capsules + 1 master (23 slots) exceed 1019 DIP height and must expose positive scroll range.
    var overflowMax = EdgeCapsuleLayout.MaxScrollOffsetDip(area, EdgeCapsuleLayout.StartTopMargin, slotCount: 23, visualOffset: 1);
    Assert(overflowMax > 100, $"expected positive max scroll for 23 slots on 1019 DIP screen, got {overflowMax}");

    // At scroll = 0: slot 1 (first real capsule) is visible, slot 22 (last capsule) is clipped below.
    _ = EdgeCapsuleLayout.ScrolledTopForIndex(1, 1, EdgeCapsuleLayout.StartTopMargin, area, 23, 0, out var firstClippedAtZero);
    _ = EdgeCapsuleLayout.ScrolledTopForIndex(22, 1, EdgeCapsuleLayout.StartTopMargin, area, 23, 0, out var lastClippedAtZero);
    Assert(!firstClippedAtZero, "expected first capsule visible at scroll=0");
    Assert(lastClippedAtZero, "expected 22nd capsule clipped below at scroll=0");

    // At scroll = overflowMax: slot 1 is clipped above, slot 22 is visible inside viewport!
    _ = EdgeCapsuleLayout.ScrolledTopForIndex(1, 1, EdgeCapsuleLayout.StartTopMargin, area, 23, overflowMax, out var firstClippedAtEnd);
    var lastTopAtEnd = EdgeCapsuleLayout.ScrolledTopForIndex(22, 1, EdgeCapsuleLayout.StartTopMargin, area, 23, overflowMax, out var lastClippedAtEnd);
    Assert(firstClippedAtEnd, "expected first capsule clipped above at max scroll");
    Assert(!lastClippedAtEnd, "expected 22nd capsule visible at max scroll");
    Assert(
        lastTopAtEnd + PaperLayoutDefaults.CapsuleHeight <= area.Bottom - EdgeCapsuleLayout.TopMargin + 0.5,
        "expected last capsule bottom within work area at max scroll");
}

static void EmptyCapsuleVisualModeRoundTrip()
{
    using var scope = new TempDirectory();
    var store = NewStore(scope.Path, DurableAtomicFileWriter.Shared);

    // Legacy config without emptyCapsuleVisualMode defaults to mist.
    File.WriteAllText(store.FilePath, """{"papers":[],"theme":"light"}""");
    var legacyLoaded = store.Load();
    Assert(
        legacyLoaded.EmptyCapsuleVisualMode == EmptyCapsuleVisualModes.Mist,
        $"expected legacy default mist, got {legacyLoaded.EmptyCapsuleVisualMode}");

    // Explicit modes round-trip cleanly.
    foreach (var mode in new[] { EmptyCapsuleVisualModes.Off, EmptyCapsuleVisualModes.Dashed, EmptyCapsuleVisualModes.Mist })
    {
        var state = NewState("dark");
        state.EmptyCapsuleVisualMode = mode;
        store.SaveJsonSync(store.SerializeState(state), version: 10);
        var loaded = store.Load();
        Assert(
            loaded.EmptyCapsuleVisualMode == mode,
            $"expected round-trip {mode}, got {loaded.EmptyCapsuleVisualMode}");
    }

    // Invalid persisted mode falls back safely to mist.
    File.WriteAllText(store.FilePath, """{"papers":[],"emptyCapsuleVisualMode":"unknown-value"}""");
    var fallbackLoaded = store.Load();
    Assert(
        fallbackLoaded.EmptyCapsuleVisualMode == EmptyCapsuleVisualModes.Mist,
        $"expected invalid value fallback mist, got {fallbackLoaded.EmptyCapsuleVisualMode}");
}

static AppState NewState(string theme) => new()
{
    Theme = theme,
    Papers = []
};

static string ReadTheme(string path)
{
    using var document = JsonDocument.Parse(File.ReadAllText(path));
    return document.RootElement.GetProperty("theme").GetString()
        ?? throw new InvalidDataException($"Missing theme in {path}");
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static void AssertThrows<TException>(Action action, string message)
    where TException : Exception
{
    try
    {
        action();
    }
    catch (TException)
    {
        return;
    }

    throw new InvalidOperationException(message);
}

static void TieredBackupCreatesAndRespectsAgeTiers()
{
    Assert(AppController.MaxPaperCount == 200, "MaxPaperCount should be upgraded to 200");
    using var scope = new TempDirectory();
    var store = NewStore(scope.Path, DurableAtomicFileWriter.Shared);
    store.SaveJsonSync(store.SerializeState(NewState("light")), version: 1);

    var mgr = new TieredBackupManager(scope.Path);
    var t0 = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
    Assert(mgr.TryRunScheduledCheck(t0), "initial tiered backup run should create archives");
    Assert(Directory.Exists(mgr.BackupDirectory), "PaperTodo-backups folder should exist");

    foreach (var tier in TieredBackupManager.DefaultTiers)
    {
        var zipPath = Path.Combine(mgr.BackupDirectory, tier.FileName);
        Assert(File.Exists(zipPath), $"missing tier archive {tier.FileName}");
        using var zip = ZipFile.OpenRead(zipPath);
        Assert(zip.GetEntry("data.json") != null, $"{tier.FileName} missing data.json");
        Assert(zip.GetEntry("backup-manifest.json") != null, $"{tier.FileName} missing manifest");
    }

    Assert(!mgr.TryRunScheduledCheck(t0.AddMinutes(3)), "should skip all tiers before 10m interval");
    Assert(mgr.TryRunScheduledCheck(t0.AddMinutes(11)), "should refresh 10m tier after 11 minutes");
}

static void PaperExporterMarkdownHtmlAndBatchZip()
{
    using var scope = new TempDirectory();
    var note = new PaperData
    {
        Id = "n1",
        Type = PaperTypes.Note,
        Title = "同步测试笔记",
        Tag = "待发",
        Content = "## 标题\n\n- **重点** 与 `代码`\n> 引用段落"
    };
    var todo = new PaperData
    {
        Id = "t1",
        Type = PaperTypes.Todo,
        Title = "今日待办",
        Items =
        [
            new PaperItem { Id = "i1", Text = "已完成任务", Done = true, Order = 0 },
            new PaperItem { Id = "i2", Text = "待处理任务", Done = false, Order = 1 }
        ]
    };

    var mdPath = Path.Combine(scope.Path, "note.md");
    var htmlPath = Path.Combine(scope.Path, "note.html");
    var zipPath = Path.Combine(scope.Path, "all.zip");

    PaperExporter.ExportSinglePaper(note, PaperExportFormat.Markdown, mdPath, p => p.Title, null);
    PaperExporter.ExportSinglePaper(note, PaperExportFormat.Html, htmlPath, p => p.Title, null);
    var count = PaperExporter.ExportBatchZip([note, todo], PaperExportFormat.Html, zipPath, p => p.Title, null);

    Assert(File.ReadAllText(mdPath).Contains("# 同步测试笔记"), "markdown export missing heading");
    Assert(File.ReadAllText(htmlPath).Contains("<strong>重点</strong>"), "html export missing formatted bold");
    Assert(count == 2 && File.Exists(zipPath), "batch zip export should pack both papers");
    using var zip = ZipFile.OpenRead(zipPath);
    Assert(zip.Entries.Count == 2, "batch zip should contain 2 files");
}

static void CrossSyncCryptoAndLargeNoteChunking()
{
    var roomId = CrossSyncCrypto.GenerateRoomId();
    var secret = CrossSyncCrypto.GenerateSecretKey();
    var uri = CrossSyncCrypto.BuildPairingUri(roomId, secret);
    Assert(CrossSyncCrypto.TryParsePairingCode(uri, out var r2, out var k2, out var b2), "pairing URI should parse");
    Assert(r2 == roomId && k2 == secret && b2 == CrossSyncCrypto.DefaultBrokerUrl, "parsed pairing fields mismatch");

    var key = CrossSyncCrypto.DeriveAesKey(secret);
    var cipher = CrossSyncCrypto.EncryptJsonUtf8("{\"hello\":\"世界\"}", key);
    var plain = CrossSyncCrypto.TryDecryptJsonUtf8(cipher, key);
    Assert(plain == "{\"hello\":\"世界\"}", "AES-GCM decrypt mismatch");

    // Flip 1 byte in ciphertext and ensure authentication tag rejects tampering
    var tampered = (byte[])cipher.Clone();
    tampered[tampered.Length / 2] ^= 0x5A;
    Assert(CrossSyncCrypto.TryDecryptJsonUtf8(tampered, key) == null, "tampered AES-GCM payload must be rejected");

    // 100 KB large note (> 64 KB EMQX ceiling) splits cleanly into chunks and reassembles losslessly
    var hugeText = string.Concat(Enumerable.Repeat("这是一段用于验证跨端分片无损重组的长笔记内容。\n", 1800));
    var payload = new SyncPaperPayload
    {
        Id = "huge1",
        Type = PaperTypes.Note,
        Title = "十万字节长文",
        Content = hugeText,
        Hlc = 1765123456789,
        Rev = 3,
        By = "pc_test"
    };
    var chunks = CrossSyncProtocol.SplitIntoChunks(payload);
    Assert(chunks.Count >= 4, $"expected >= 4 chunks for ~100KB note, got {chunks.Count}");
    var restored = CrossSyncProtocol.TryReassembleChunks(chunks);
    Assert(restored != null && restored.Content == hugeText && restored.Title == "十万字节长文", "chunk reassembly mismatch");
}

static void CrossSyncHlcAntiZombieAndTrashGc()
{
    Assert(CrossSyncProtocol.IsIncomingNewer(200, 1, "a", 100, 9, "z"), "higher HLC must win");
    Assert(!CrossSyncProtocol.IsIncomingNewer(100, 9, "z", 200, 1, "a"), "lower HLC must be rejected (anti-zombie)");
    Assert(CrossSyncProtocol.IsIncomingNewer(200, 2, "a", 200, 1, "z"), "higher rev on equal HLC must win");

    var ledger = new SyncLedger();
    var t0 = 1_700_000_000_000L;
    ledger.Entries["p_old"] = new SyncPaperLedgerEntry
    {
        Id = "p_old",
        State = SyncPaperStates.Trashed,
        TrashedAt = t0,
        Hlc = t0,
        Rev = 2,
        By = "pc"
    };
    Assert(!CrossSyncProtocol.RunTrashAndTombstoneGc(ledger, t0 + 10L * 86400_000L, "pc"), "trash < 30 days must stay");
    Assert(CrossSyncProtocol.RunTrashAndTombstoneGc(ledger, t0 + 31L * 86400_000L, "pc"), "trash > 30 days must become purged");
    Assert(ledger.Entries["p_old"].State == SyncPaperStates.Purged, "expired trash should be purged tombstone");
    Assert(CrossSyncProtocol.RunTrashAndTombstoneGc(ledger, t0 + 220L * 86400_000L, "pc"), "purged > 180 days should prune");
    Assert(!ledger.Entries.ContainsKey("p_old"), "expired tombstone should be removed");
}

static void QrCodeMatrixEncodesPairingUri()
{
    var uri = CrossSyncCrypto.BuildPairingUri(CrossSyncCrypto.GenerateRoomId(), CrossSyncCrypto.GenerateSecretKey());
    var matrix = QrCodeRenderer.Encode(uri);
    var size = matrix.GetLength(0);
    Assert(size >= 29 && size <= 57 && (size - 17) % 4 == 0, $"unexpected QR matrix size {size}");
    // Verify top-left 7x7 finder corners
    Assert(matrix[0, 0] && matrix[0, 6] && matrix[6, 0] && matrix[6, 6] && matrix[3, 3], "QR top-left finder invalid");
    Assert(!matrix[1, 1] && !matrix[1, 5] && !matrix[5, 1] && !matrix[5, 5], "QR finder white ring invalid");
}

internal sealed class TestFileOperations : IDurableAtomicFileOperations
{
    public Exception? FlushFailure { get; init; }
    public int ReplaceFailuresRemaining { get; set; }
    public int ReplaceCount { get; private set; }
    public int DelayCount { get; private set; }

    public void FlushToDisk(FileStream stream)
    {
        if (FlushFailure != null)
        {
            throw FlushFailure;
        }

        stream.Flush(flushToDisk: true);
    }

    public void Replace(string tempPath, string targetPath)
    {
        ReplaceCount++;
        if (ReplaceFailuresRemaining > 0)
        {
            ReplaceFailuresRemaining--;
            throw new IOException("Injected transient sharing failure");
        }

        File.Move(tempPath, targetPath, overwrite: true);
    }

    public void Delay(TimeSpan delay)
    {
        DelayCount++;
    }

    public void Delete(string path)
    {
        File.Delete(path);
    }
}

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "PaperTodo.PersistenceChecks.3x",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch
        {
        }
    }
}
