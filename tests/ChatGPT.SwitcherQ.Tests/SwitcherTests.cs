using System.IO;
using System.Text;
using System.Text.Json;
using ChatGPT.SwitcherQ.App;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Diagnostics;
using ChatGPT.SwitcherQ.Launcher;
using ChatGPT.SwitcherQ.ProcessManager;
using ChatGPT.SwitcherQ.Profiles;
using ChatGPT.SwitcherQ.Security;
using ChatGPT.SwitcherQ.Storage;
using ChatGPT.SwitcherQ.Updater;
using Xunit;

namespace ChatGPT.SwitcherQ.Tests;

public sealed class SwitcherTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppLayout _layout;
    private readonly SwitcherLogger _logger;
    private readonly AtomicStateStore _store;
    private readonly ProfileService _profiles;

    public SwitcherTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"csq-tests-{Guid.NewGuid():N}");
        _layout = new AppLayout(
            rootDirectory: Path.Combine(_tempRoot, "app"),
            mainCodexHome: Path.Combine(_tempRoot, "main-codex"),
            mainElectronDataCandidate: Path.Combine(_tempRoot, "main-electron"),
            localAppData: Path.Combine(_tempRoot, "local"),
            desktopDirectory: Path.Combine(_tempRoot, "desktop"),
            startupDirectory: Path.Combine(_tempRoot, "startup"));
        _layout.EnsureBaseDirectories();
        Directory.CreateDirectory(_layout.MainCodexHome);
        Directory.CreateDirectory(_layout.MainElectronDataCandidate);
        _logger = new SwitcherLogger(_layout);
        _store = new AtomicStateStore(_layout, _logger);
        _profiles = new ProfileService(_layout, _store, _logger);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Theory]
    [InlineData("..", false)]
    [InlineData("../evil", false)]
    [InlineData("a\\b", false)]
    [InlineData("CON", false)]
    [InlineData("nul", false)]
    [InlineData("settings.json", false)]
    [InlineData(".lock", false)]
    [InlineData("accounts.json", false)]
    [InlineData("", false)]
    [InlineData("profile-001", true)]
    [InlineData("work_team", true)]
    public void PathGuard_ValidatesProfileIds(string id, bool expected)
    {
        Assert.Equal(expected, PathGuard.IsValidProfileId(id));
    }

    [Fact]
    public void PathGuard_StrictContainmentPreventsEscape()
    {
        Assert.True(PathGuard.IsStrictlyInside(_layout.GetProfileRoot("profile-001"), _layout.ProfilesDirectory));
        Assert.False(PathGuard.IsStrictlyInside(_layout.ProfilesDirectory, _layout.ProfilesDirectory));
        Assert.False(PathGuard.IsStrictlyInside(Path.Combine(_layout.ProfilesDirectory, "..", "settings.json"), _layout.ProfilesDirectory));
    }

    [Fact]
    public void SecretRedactor_StripsJwtApiKeyBearerAndPaths()
    {
        var fakeJwt = "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3OCIsImVtYWlsIjoidGVzdEBleGFtcGxlLmNvbSJ9.signaturepart1234";
        var raw = $"token={fakeJwt} key=sk-1234567890abcdefghij auth=Bearer supersecret999 home={Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)}\\secret";
        var redacted = SecretRedactor.Redact(raw, redactUserProfilePath: true);

        Assert.DoesNotContain(fakeJwt, redacted);
        Assert.DoesNotContain("sk-1234567890abcdefghij", redacted);
        Assert.DoesNotContain("supersecret999", redacted);
        Assert.Contains("[REDACTED_JWT]", redacted);
        Assert.Contains("[REDACTED_KEY]", redacted);
        Assert.Contains("%USERPROFILE%", redacted);
    }

    [Fact]
    public void AuthClaimsReader_ReadsDisplayInfoWithoutRawTokenExposure()
    {
        var codexDir = Path.Combine(_tempRoot, "auth-sample");
        Directory.CreateDirectory(codexDir);
        var payload = new
        {
            email = "alice@example.com",
            name = "Alice",
            sub = "user-123",
            __claim = "ignore"
        };
        var payloadJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["email"] = "alice@example.com",
            ["name"] = "Alice",
            ["https://api.openai.com/auth"] = new Dictionary<string, object>
            {
                ["chatgpt_plan_type"] = "plus",
                ["chatgpt_user_id"] = "usr_abc",
                ["chatgpt_account_id"] = "ws_xyz"
            }
        });
        _ = payload;
        var jwt = $"eyJhbGciOiJub25lIn0.{Base64Url(payloadJson)}.sig";
        var authJson = JsonSerializer.Serialize(new
        {
            auth_mode = "chatgpt",
            tokens = new { id_token = jwt, access_token = "secret-access", refresh_token = "secret-refresh" }
        });
        File.WriteAllText(Path.Combine(codexDir, "auth.json"), authJson);

        var info = AuthClaimsReader.ReadDisplayInfo(codexDir);
        Assert.NotNull(info);
        Assert.Equal("alice@example.com", info!.Email);
        Assert.Equal("Plus", info.FormattedPlan);
        Assert.NotNull(info.IdentityFingerprintHash);
        Assert.Equal(64, info.IdentityFingerprintHash!.Length); // SHA-256 hex
        Assert.DoesNotContain("usr_abc", info.IdentityFingerprintHash);
    }

    [Fact]
    public void AtomicStateStore_RecoversFromBackupAndFailsClosedWhenBothCorrupt()
    {
        _profiles.CreateProfile("Primary", "#FF8A5B", "sparkles", false);
        _profiles.CreateProfile("Secondary", "#9467E8", "code", false);
        _store.SaveBackupSnapshot("unit");
        Assert.NotEmpty(_store.ListBackups());

        // Corrupt primary settings.json; backup should recover it seamlessly.
        File.WriteAllText(_layout.SettingsPath, "{ BROKEN JSON !!!");
        var recovered = _store.Load();
        Assert.True(recovered.RecoveredFromBackup);
        Assert.Equal(2, recovered.Document.Profiles.Count);

        // Corrupt backup too; must fail closed without erasing primary.
        File.WriteAllText(_layout.SettingsBackupPath, "NOT JSON");
        Assert.Throws<SwitcherException>(() => _store.Load());
    }

    [Fact]
    public void ProfileService_CreatesIsolatedNoBomConfigAndSkipsOrphanFolders()
    {
        // Place an unregistered orphan folder at profile-001.
        Directory.CreateDirectory(_layout.GetProfileRoot("profile-001"));
        var p = _profiles.CreateProfile("Work", "#FF8A5B", "briefcase", autoLaunch: true);
        Assert.Equal("profile-002", p.Id); // Never reuses orphan profile-001!

        var tomlPath = Path.Combine(_layout.GetCodexHome(p.Id), "config.toml");
        Assert.True(File.Exists(tomlPath));
        Assert.False(ProfileService.HasUtf8Bom(tomlPath));
        var content = File.ReadAllText(tomlPath);
        Assert.Contains("cli_auth_credentials_store = \"file\"", content);
        Assert.Contains("sandbox = \"unelevated\"", content);

        // Duplicate name rejected.
        Assert.Throws<SwitcherException>(() => _profiles.CreateProfile("work", "#9467E8", "user", false));

        // Keep-data removal preserves profile directory.
        _profiles.RemoveProfile(p.Id, deleteUserData: false, isCurrentlyRunning: false);
        Assert.True(Directory.Exists(_layout.GetProfileRoot(p.Id)));
        Assert.Empty(_store.Load().Document.Profiles);

        // Delete-data blocked when running.
        var p2 = _profiles.CreateProfile("Personal", "#34D399", "user", false);
        Assert.Throws<SwitcherException>(() => _profiles.RemoveProfile(p2.Id, deleteUserData: true, isCurrentlyRunning: true));
        Assert.True(Directory.Exists(_layout.GetProfileRoot(p2.Id)));

        // Delete-data succeeds when stopped.
        _profiles.RemoveProfile(p2.Id, deleteUserData: true, isCurrentlyRunning: false);
        Assert.False(Directory.Exists(_layout.GetProfileRoot(p2.Id)));
    }

    [Fact]
    public void CommandLineParser_ParsesQuotedSpacedAndHelperArgs()
    {
        Assert.Equal(@"C:\Users\My User\AppData\Local\ChatGPTSwitcherQ\profiles\profile-001\electron",
            CommandLineParser.ExtractUserDataDir("chatgpt-desktop.exe --user-data-dir=\"C:\\Users\\My User\\AppData\\Local\\ChatGPTSwitcherQ\\profiles\\profile-001\\electron\""));
        Assert.Equal(@"C:\A B\data",
            CommandLineParser.ExtractUserDataDir("\"--user-data-dir=C:\\A B\\data\""));
        Assert.Null(CommandLineParser.ExtractUserDataDir("ChatGPT.exe"));
        Assert.True(CommandLineParser.IsHelperProcess("ChatGPT.exe --type=renderer --user-data-dir=foo"));
        Assert.False(CommandLineParser.IsHelperProcess("ChatGPT.exe --user-data-dir=foo"));
    }

    [Fact]
    public void Launcher_StripsInheritedProfileAndElectronEnvVars()
    {
        Environment.SetEnvironmentVariable("CODEX_HOME", "C:\\bad");
        Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", "1");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "sk-leak");
        Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", "http://bad");
        try
        {
            var psi = ChatGptLauncher.CreateCleanStartInfo("chatgpt-desktop.exe");
            Assert.DoesNotContain(psi.Environment.Keys, k => k.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(psi.Environment.Keys, k => k.StartsWith("ELECTRON_", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(psi.Environment.Keys, k => k.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(psi.Environment.Keys, k => k.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", null);
            Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", null);
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", null);
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", null);
        }
    }

    [Fact]
    public async Task ProcessManager_ParallelLaunchFocusGracefulCloseAndFailClosed()
    {
        var p1 = _profiles.CreateProfile("Work", "#FF8A5B", "briefcase", false);
        var p2 = _profiles.CreateProfile("Personal", "#9467E8", "user", false);

        var fake = new FakeRuntime();
        // Main ChatGPT already running at PID 100.
        fake.AddProcess(100, null, isHelper: false);

        var pm = new ProfileProcessManager(_layout, _profiles, fake, fake, fake, _logger)
        {
            LaunchTimeout = TimeSpan.FromSeconds(2),
            QuitTimeout = TimeSpan.FromSeconds(2),
            OpenAllSpacing = TimeSpan.Zero
        };

        var state = _store.Load().Document;
        var pid1 = await pm.OpenOrFocusProfileAsync(p1, state.Preferences);
        var pid2 = await pm.OpenOrFocusProfileAsync(p2, state.Preferences);
        Assert.NotEqual(pid1, pid2);
        Assert.NotEqual(100, pid1);

        // Re-launching running p1 focuses it instead of spawning duplicate.
        var launchesBefore = fake.LaunchCount;
        var pid1Again = await pm.OpenOrFocusProfileAsync(p1, state.Preferences);
        Assert.Equal(pid1, pid1Again);
        Assert.Equal(launchesBefore, fake.LaunchCount);
        Assert.Contains(pid1, fake.FocusedPids);

        // Closing p1 leaves p2 and Main running.
        Assert.True(await pm.CloseProfileAsync(p1, restoreExtensionIfNeeded: false));
        var snap = pm.CaptureSnapshot(state);
        Assert.True(snap.Main.IsRunning);
        Assert.Equal(ProfileRuntimeStatus.AuthRequired, snap.Profiles.First(x => x.Profile.Id == p1.Id).Status);
        Assert.Equal(ProfileRuntimeStatus.Running, snap.Profiles.First(x => x.Profile.Id == p2.Id).Status);

        // CloseAllManaged never closes Main (PID 100).
        var (closed, stuck) = await pm.CloseAllManagedAsync(state.Profiles, restoreExtensionIfNeeded: false);
        Assert.Equal(1, closed);
        Assert.Empty(stuck);
        Assert.True(pm.CaptureSnapshot(state).Main.IsRunning);

        // Fail-closed when process inspection is incomplete.
        fake.Incomplete = true;
        await Assert.ThrowsAsync<SwitcherException>(() => pm.OpenOrFocusProfileAsync(p1, state.Preferences));
        await Assert.ThrowsAsync<SwitcherException>(() => pm.CloseAllManagedAsync(state.Profiles, false));
    }

    [Fact]
    public void ProfileIconRenderer_GeneratesValidMultiSizeIco()
    {
        var ico = Path.Combine(_tempRoot, "badge.ico");
        ProfileIconRenderer.SaveBadgeIcon(ico, "#9467E8", "Work Team");
        var bytes = File.ReadAllBytes(ico);
        Assert.True(bytes.Length > 1000);
        Assert.Equal(0, bytes[0]);
        Assert.Equal(0, bytes[1]);
        Assert.Equal(1, bytes[2]); // ICO type
        Assert.Equal(0, bytes[3]);
        Assert.Equal(7, bytes[4]); // 7 embedded sizes (16..256)
    }

    [Fact]
    public void Diagnostics_RedactsSensitiveValuesAndChecksExtension()
    {
        var fake = new FakeRuntime();
        var pm = new ProfileProcessManager(_layout, _profiles, fake, fake, fake, _logger);
        var diag = new DiagnosticsService(_layout, fake, pm, _logger);
        _profiles.CreateProfile("Client", "#FF6478", "globe", false);
        _logger.Info("sample sk-1234567890abcdefghij leaked line");
        var report = diag.Generate(_store.Load().Document);
        Assert.DoesNotContain("sk-1234567890abcdefghij", report.ShareSafeReportText);
        Assert.Contains("OpenAI.Codex", report.ShareSafeReportText);
        var upd = new UpdateMetadataService().GetLocalStatus(fake.Installation);
        Assert.Contains(AppConstants.AppVersion, upd.Summary);
    }

    [Fact]
    public void MainAccountSync_CopiesPluginsAndMergesMcpWithoutLeakingAuthOrNodeRepl()
    {
        var p = _profiles.CreateProfile("SyncTarget", "#FF8A5B", "sparkles", false);
        var targetCodex = _layout.GetCodexHome(p.Id);
        var targetExistingPlugin = Path.Combine(targetCodex, "plugins", "cache", "trailofbits", "audit", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(targetExistingPlugin)!);
        File.WriteAllText(targetExistingPlugin, "keep-me");

        // Pre-seed Main .codex plugins + secret files + staging dir + config.toml
        var mainPluginDir = Path.Combine(_layout.MainCodexHome, "plugins", "cache", "created-by-me-remote", "q1-windows-automation", "7.1.0");
        Directory.CreateDirectory(mainPluginDir);
        File.WriteAllText(Path.Combine(mainPluginDir, ".mcp.json"), "{\"mcpServers\":{}}");
        File.WriteAllText(Path.Combine(mainPluginDir, "auth.json"), "SECRET_MUST_NOT_COPY");
        File.WriteAllText(Path.Combine(mainPluginDir, ".env"), "API_KEY=SECRET");
        var stagingDir = Path.Combine(_layout.MainCodexHome, "plugins", "cache", ".remote-plugin-install-staging");
        Directory.CreateDirectory(stagingDir);
        File.WriteAllText(Path.Combine(stagingDir, "tmp.txt"), "skip");

        var mainEscaped = _layout.MainCodexHome.Replace("\\", "\\\\");
        var mainToml = $"""
            [marketplaces.openai-bundled]
            source_type = "local"
            source = "{mainEscaped}\\plugins\\cache\\openai-bundled"

            [plugins."q1-windows-automation@created-by-me-remote"]
            enabled = true

            [mcp_servers.node_repl]
            command = "node_repl.exe"
            args = [
              "line1",
              "[not-a-header]"
            ]

            [mcp_servers.node_repl.env]
            CODEX_HOME = "{mainEscaped}"

            [mcp_servers.blender_bridge]
            command = "python.exe"
            args = ["bridge.py"]

            [mcp_servers.blender_bridge.env]
            PORT = "9876"
            """;
        File.WriteAllText(Path.Combine(_layout.MainCodexHome, "config.toml"), mainToml);

        // Add target-only plugin to target config.toml and own node_repl section.
        var targetTomlPath = Path.Combine(targetCodex, "config.toml");
        var existingTargetToml = File.ReadAllText(targetTomlPath) + """

            [plugins."audit@trailofbits"]
            enabled = true

            [mcp_servers.node_repl.env]
            CODEX_HOME = "TARGET_HOME_KEEP"
            """;
        File.WriteAllText(targetTomlPath, existingTargetToml);

        var sync = new MainAccountSyncService(_layout, _logger);
        var preview = sync.InspectMain();
        Assert.Equal(1, preview.MarketplaceCount);
        Assert.Equal(1, preview.PluginCount);
        Assert.Equal(1, preview.UserMcpServerCount); // blender_bridge only, not node_repl
        Assert.Equal(2, preview.SkippedRuntimeMcpCount); // node_repl + node_repl.env
        Assert.Equal(1, preview.PluginFileCount); // .mcp.json only

        var report = sync.SyncToProfiles(new[] { p });
        Assert.Equal(1, report.SucceededProfiles);
        Assert.Equal(1, report.TotalCopiedFiles);
        Assert.Equal(4, report.TotalMergedSections); // marketplace + plugin + blender_bridge + blender_bridge.env

        // Verify plugin copied, secrets/staging skipped, target-only plugin preserved.
        var copiedMcp = Path.Combine(targetCodex, "plugins", "cache", "created-by-me-remote", "q1-windows-automation", "7.1.0", ".mcp.json");
        Assert.True(File.Exists(copiedMcp));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(copiedMcp)!, "auth.json")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(copiedMcp)!, ".env")));
        Assert.False(Directory.Exists(Path.Combine(targetCodex, "plugins", "cache", ".remote-plugin-install-staging")));
        Assert.True(File.Exists(targetExistingPlugin));

        // Verify merged config.toml is UTF-8 without BOM, preserves isolation & target node_repl, rewrites source path.
        Assert.False(ProfileService.HasUtf8Bom(targetTomlPath));
        var merged = File.ReadAllText(targetTomlPath);
        Assert.Contains("cli_auth_credentials_store = \"file\"", merged);
        Assert.Contains("sandbox = \"unelevated\"", merged);
        Assert.Contains("[plugins.\"audit@trailofbits\"]", merged);
        Assert.Contains("[plugins.\"q1-windows-automation@created-by-me-remote\"]", merged);
        Assert.Contains("[mcp_servers.blender_bridge]", merged);
        Assert.Contains("PORT = \"9876\"", merged);
        Assert.Contains("TARGET_HOME_KEEP", merged);
        Assert.DoesNotContain(mainEscaped, merged);
        Assert.Contains(targetCodex.Replace("\\", "\\\\"), merged);
        Assert.NotNull(report.Results[0].BackupPath);
        Assert.True(File.Exists(report.Results[0].BackupPath!));
    }

    [Fact]
    public void ProtocolRegistry_SanitizesUrlsAndRedactsQueryStrings()
    {
        Assert.Equal("codex://auth/callback?code=abc&state=123",
            ProtocolRegistryService.SanitizeToCodexUrl("codex://auth/callback?code=abc&state=123"));
        Assert.Equal("codex://auth/callback?code=xyz",
            ProtocolRegistryService.SanitizeToCodexUrl("codex-q-profile-001://auth/callback?code=xyz", expectedProfileId: "profile-001"));
        Assert.Equal("codex://open/project/1",
            ProtocolRegistryService.SanitizeToCodexUrl("codex-q-profile-002://open/project/1"));

        // Mismatched profile scheme rejected.
        Assert.Throws<SwitcherException>(() =>
            ProtocolRegistryService.SanitizeToCodexUrl("codex-q-profile-002://auth/callback", expectedProfileId: "profile-001"));

        // Dangerous schemes rejected.
        Assert.Throws<SwitcherException>(() => ProtocolRegistryService.SanitizeToCodexUrl("http://evil.com"));
        Assert.Throws<SwitcherException>(() => ProtocolRegistryService.SanitizeToCodexUrl("file:///C:/Windows/System32/cmd.exe"));
        Assert.Throws<SwitcherException>(() => ProtocolRegistryService.SanitizeToCodexUrl("javascript:alert(1)"));
        Assert.Throws<SwitcherException>(() => ProtocolRegistryService.SanitizeToCodexUrl("codex://foo\r\nbar"));

        // Log redaction hides OAuth query strings & fragments.
        var redacted = ProtocolRegistryService.RedactUrlForLog("codex://auth/callback?code=SUPER_SECRET_CODE&state=ABC#frag");
        Assert.DoesNotContain("SUPER_SECRET_CODE", redacted);
        Assert.DoesNotContain("frag", redacted);
        Assert.Contains("codex://auth/callback?[REDACTED]", redacted);
    }

    [Fact]
    public void ProtocolRegistry_RegistersAndUnregistersProfileSchemeInHkcu()
    {
        var p = new ProfileRecord { Id = "profile-997", DisplayName = "Protocol Unit Test" };
        try
        {
            ProtocolRegistryService.RegisterProfileScheme(p, @"C:\Fake\ChatGPTSwitcherQ.exe", null, _logger);
            Assert.True(ProtocolRegistryService.IsProfileSchemeRegistered(p.Id));
            Assert.Equal("codex-q-profile-997://", p.ProtocolUriExample);
        }
        finally
        {
            ProtocolRegistryService.UnregisterProfileScheme(p.Id, _logger);
        }
        Assert.False(ProtocolRegistryService.IsProfileSchemeRegistered(p.Id));
    }

    [Fact]
    public void NativeProcessInspector_ReadsRealInstalledProcessesWithoutCrash()
    {
        var inspector = new NativeProcessInspector();
        var scan = inspector.Scan();
        Assert.False(scan.InspectionIncomplete, scan.Warning ?? "Unexpected incomplete scan");
        // Verify real detector works on this Windows PC.
        var realInstall = new PackageDetector(AppLayout.Default()).Detect();
        Assert.True(realInstall.IsInstalled, realInstall.ErrorMessage ?? "OpenAI.Codex expected on this machine");
        Assert.NotNull(realInstall.PreferredLaunchPath);
    }

    [Fact]
    public void CodexNotifyHook_ChainsExistingCommandIsIdempotentAndRestores()
    {
        var p = _profiles.CreateProfile("NotifyTest", "#FF8A5B", "sparkles", false);
        var codexHome = _layout.GetCodexHome(p.Id);
        var cfgPath = Path.Combine(codexHome, "config.toml");
        var originalNotify = "notify = [ \"C:\\\\Program Files\\\\Fake\\\\codex-computer-use.exe\", \"turn-ended\" ]\n";
        File.WriteAllText(cfgPath, originalNotify + File.ReadAllText(cfgPath), new UTF8Encoding(false));

        var hooks = new CodexNotifyHookService(_layout, _logger);
        var exe = @"C:\Apps\ChatGPTSwitcherQ.exe";

        Assert.True(hooks.EnsureNotifyHook(p.Id, exe, enabled: true));
        Assert.False(hooks.EnsureNotifyHook(p.Id, exe, enabled: true)); // idempotent
        Assert.False(ProfileService.HasUtf8Bom(cfgPath));

        var (active, hasChained) = hooks.InspectHook(p.Id);
        Assert.True(active);
        Assert.True(hasChained);
        var chained = hooks.ReadChainedCommand(p.Id);
        Assert.NotNull(chained);
        Assert.Equal(@"C:\Program Files\Fake\codex-computer-use.exe", chained![0]);
        Assert.Equal("turn-ended", chained[1]);

        Assert.True(hooks.EnsureNotifyHook(p.Id, exe, enabled: false));
        var restored = File.ReadAllText(cfgPath);
        Assert.Contains("codex-computer-use.exe", restored);
        Assert.False(hooks.InspectHook(p.Id).IsActive);
        Assert.Null(hooks.ReadChainedCommand(p.Id));
    }

    [Fact]
    public void MainAccountSync_HandlesMultilineStringsNestedArraysAndInlineComments()
    {
        var toml = """"
            [plugins."test@custom"] # inline comment
            enabled = true
            desc = """
            [not-a-section]
            """
            matrix = [
              [1, 2],
              [3, 4]
            ]

            [mcp_servers.alpha]
            command = "alpha.exe"
            """";
        var doc = MainAccountSyncService.ParseTomlDocument(toml);
        Assert.Equal(2, doc.Sections.Count);
        Assert.Equal("[plugins.\"test@custom\"]", doc.Sections[0].Header);
        Assert.Equal("[mcp_servers.alpha]", doc.Sections[1].Header);
    }

    [Fact]
    public void ProfileService_MoveRespectsPinnedGroupAndSanitizeFileLabel()
    {
        var p1 = _profiles.CreateProfile("One", "#FF8A5B", "sparkles", false);
        var p2 = _profiles.CreateProfile("Two", "#9467E8", "code", false);
        var p3 = _profiles.CreateProfile("Three", "#34D399", "user", false);
        _profiles.TogglePinned(p1.Id);
        _profiles.MoveProfile(p3.Id, -1); // moves before p2, still below pinned p1
        var ordered = _profiles.GetOrderedProfiles(_store.Load().Document.Preferences);
        Assert.Equal(new[] { p1.Id, p3.Id, p2.Id }, ordered.Select(x => x.Id).ToArray());

        // Cross-group drag updates IsPinned cleanly
        _profiles.ReorderProfileTo(p2.Id, p1.Id);
        var after = _profiles.GetOrderedProfiles(_store.Load().Document.Preferences);
        Assert.True(after.First(x => x.Id == p2.Id).IsPinned);

        // SanitizeFileLabel strips traversal & separators
        Assert.DoesNotContain("/", PathGuard.SanitizeFileLabel("../a/b:c\\d"));
        Assert.DoesNotContain("\\", PathGuard.SanitizeFileLabel("../a/b:c\\d"));
        Assert.DoesNotContain(":", PathGuard.SanitizeFileLabel("../a/b:c\\d"));
    }

    [Fact]
    public async Task ProcessManager_RetriesTaggingDetectsHelpersAndForceCloseSparesMain()
    {
        var p = _profiles.CreateProfile("TagTest", "#38BDF8", "rocket", false);
        var fake = new FakeRuntime { DeferTagSuccessUntilAttempt = 2 };
        fake.AddProcess(100, null, isHelper: false); // Main
        var pm = new ProfileProcessManager(_layout, _profiles, fake, fake, fake, _logger)
        {
            LaunchTimeout = TimeSpan.FromSeconds(2),
            QuitTimeout = TimeSpan.FromSeconds(1),
            OpenAllSpacing = TimeSpan.Zero
        };
        var state = _store.Load().Document;
        var pid = await pm.OpenOrFocusProfileAsync(p, state.Preferences);
        Assert.True(await pm.TagWindowWhenReadyAsync(pid, p, state.Preferences, TimeSpan.FromSeconds(2)));
        Assert.True(fake.TagCalls >= 2);

        // Add lingering helper process for p and verify includeHelpers detects it
        var electronNorm = PathGuard.NormalizePath(_layout.GetElectronData(p.Id));
        fake.AddProcess(999, electronNorm, isHelper: true);
        Assert.True(pm.IsProfileRunning(p.Id, includeHelpers: true));
    }

    [Fact]
    public void ProfileIconRenderer_GeneratesBothIcoAndPng()
    {
        var ico = Path.Combine(_tempRoot, "badge-v2.ico");
        var png = Path.Combine(_tempRoot, "badge-v2.png");
        ProfileIconRenderer.SaveBadgeIcon(ico, png, "#FF8A5B", "Work Alpha");
        Assert.True(File.Exists(ico) && new FileInfo(ico).Length > 1000);
        Assert.True(File.Exists(png) && new FileInfo(png).Length > 500);
    }

    [Fact]
    public void Win32WindowController_FormatsAccountWindowTitleCleanly()
    {
        Assert.Equal("Work", Win32WindowController.FormatAccountWindowTitle("Work", ""));
        Assert.Equal("Work", Win32WindowController.FormatAccountWindowTitle("Work", "ChatGPT"));
        Assert.Equal("Work", Win32WindowController.FormatAccountWindowTitle("Work", "Codex"));
        Assert.Equal("Work — Sprint Review", Win32WindowController.FormatAccountWindowTitle("Work", "Sprint Review - ChatGPT"));
        Assert.Equal("Work — Sprint Review", Win32WindowController.FormatAccountWindowTitle("Work", "Work — Sprint Review"));
    }

    [Fact]
    public void ProfileService_DiscoversRestoresAndDeletesOrphansAndClearsCacheSafely()
    {
        // Create orphan folder with auth-like layout and disposable caches.
        var orphanId = "profile-005";
        var codexDir = _layout.GetCodexHome(orphanId);
        var electronDir = _layout.GetElectronData(orphanId);
        Directory.CreateDirectory(codexDir);
        Directory.CreateDirectory(Path.Combine(electronDir, "Cache"));
        Directory.CreateDirectory(Path.Combine(electronDir, "Default", "GPUCache"));
        Directory.CreateDirectory(Path.Combine(electronDir, "Local Storage"));
        File.WriteAllText(Path.Combine(codexDir, "config.toml"), "cli_auth_credentials_store = \"file\"\n");
        File.WriteAllText(Path.Combine(electronDir, "Cache", "blob.bin"), new string('A', 2048));
        File.WriteAllText(Path.Combine(electronDir, "Default", "GPUCache", "shader.bin"), new string('B', 1024));
        File.WriteAllText(Path.Combine(electronDir, "Local Storage", "keep.db"), "KEEP_ME");

        var orphans = _profiles.DiscoverOrphanProfiles();
        Assert.Single(orphans);
        Assert.Equal(orphanId, orphans[0].ProfileId);

        var restored = _profiles.RestoreOrphanProfile(orphanId, "Recovered");
        Assert.Equal("Recovered", restored.DisplayName);
        Assert.Empty(_profiles.DiscoverOrphanProfiles());

        // Clear cache blocked while running, succeeds when stopped, preserves Local Storage and config.toml.
        Assert.Throws<SwitcherException>(() => _profiles.ClearElectronCache(orphanId, isCurrentlyRunning: true));
        var freed = _profiles.ClearElectronCache(orphanId, isCurrentlyRunning: false);
        Assert.True(freed >= 3072);
        Assert.True(File.Exists(Path.Combine(electronDir, "Local Storage", "keep.db")));
        Assert.True(File.Exists(Path.Combine(codexDir, "config.toml")));

        // Recent session counter counts recent .jsonl files passively.
        var sessDir = Path.Combine(codexDir, "sessions", "2026", "12");
        Directory.CreateDirectory(sessDir);
        File.WriteAllText(Path.Combine(sessDir, "rollout-1.jsonl"), "{}");
        Assert.Equal(1, ProfileService.CountRecentSessionFiles(codexDir, TimeSpan.FromHours(5)));
    }

    [Fact]
    public void MainAccountSync_SelectiveSkillsAndAgentsMdAndNotifyChainRefresh()
    {
        var p = _profiles.CreateProfile("SelectiveTarget", "#9467E8", "code", false);
        var mainSkill = Path.Combine(_layout.MainCodexHome, "skills", "demo", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(mainSkill)!);
        File.WriteAllText(mainSkill, "# demo skill");
        File.WriteAllText(Path.Combine(_layout.MainCodexHome, "AGENTS.md"), "# agents rules");

        var sync = new MainAccountSyncService(_layout, _logger);
        var preview = sync.InspectMain();
        Assert.Equal(1, preview.SkillFileCount);
        Assert.True(preview.HasAgentsMd);

        // When CopySkills=false and CopyAgentsMd=false, neither is copied.
        sync.SyncToProfiles(new[] { p }, new SyncOptions(CopyPlugins: false, MergeMcpServers: false, CopySkills: false, CopyAgentsMd: false));
        Assert.False(File.Exists(Path.Combine(_layout.GetCodexHome(p.Id), "AGENTS.md")));

        // When enabled, both are copied cleanly.
        sync.SyncToProfiles(new[] { p }, new SyncOptions(CopyPlugins: false, MergeMcpServers: false, CopySkills: true, CopyAgentsMd: true));
        Assert.True(File.Exists(Path.Combine(_layout.GetCodexHome(p.Id), "skills", "demo", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(_layout.GetCodexHome(p.Id), "AGENTS.md")));

        // Notify chain path refresh after OpenAI.Codex update.
        var fakeNewPkg = Path.Combine(_tempRoot, "OpenAI.Codex_27.0.0.0_x64__abc");
        var newExe = Path.Combine(fakeNewPkg, "app", "resources", "codex-computer-use.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(newExe)!);
        File.WriteAllText(newExe, "exe");
        var chainPath = _layout.GetNotifyChainPath(p.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(chainPath)!);
        File.WriteAllText(chainPath, JsonSerializer.Serialize(new[]
        {
            @"C:\Program Files\WindowsApps\OpenAI.Codex_26.1218.6710.0_x64__old\app\resources\codex-computer-use.exe",
            "turn-ended"
        }));
        var hooks = new CodexNotifyHookService(_layout, _logger);
        Assert.True(hooks.TryRefreshChainedCodexPath(p.Id, fakeNewPkg));
        Assert.Equal(newExe, hooks.ReadChainedCommand(p.Id)![0]);
    }

    [Fact]
    public void ProfileIconRenderer_ProducesDistinctIconsPerSymbolAndStyleAndHashesFilenames()
    {
        var dir = Path.Combine(_tempRoot, "icon-tests");
        Directory.CreateDirectory(dir);

        // Create a self-contained fake official glyph PNG so ChatGptBadge test doesn't depend on host install
        var fakeInstall = Path.Combine(dir, "fake-codex-pkg");
        var fakeGlyph = Path.Combine(fakeInstall, "assets", "Square44x44Logo.targetsize-256_altform-unplated.png");
        Directory.CreateDirectory(Path.GetDirectoryName(fakeGlyph)!);
        using (var gbmp = new System.Drawing.Bitmap(64, 64))
        using (var gg = System.Drawing.Graphics.FromImage(gbmp))
        {
            gg.Clear(System.Drawing.Color.Transparent);
            using var white = new System.Drawing.SolidBrush(System.Drawing.Color.White);
            gg.DrawEllipse(new System.Drawing.Pen(white, 8), 10, 10, 44, 44);
            gbmp.Save(fakeGlyph, System.Drawing.Imaging.ImageFormat.Png);
        }

        // Distinct rendered PNG bytes across ProfileSymbol keys
        byte[] RenderBytes(string key, ProfileIconStyle style = ProfileIconStyle.ProfileSymbol, string? customPath = null, string? installLoc = null)
        {
            var ico = Path.Combine(dir, $"{key}-{style}.ico");
            var png = Path.Combine(dir, $"{key}-{style}.png");
            ProfileIconRenderer.SaveBadgeIcon(ico, png, "#FF8A5B", "Work", installLoc, key, style, customPath);
            Assert.True(File.Exists(ico));
            Assert.True(File.Exists(png));
            return File.ReadAllBytes(png);
        }

        var briefcase = RenderBytes("briefcase");
        var rocket = RenderBytes("rocket");
        var code = RenderBytes("code");
        var flame = RenderBytes("flame");
        var chatGpt = RenderBytes("briefcase", ProfileIconStyle.ChatGptBadge, installLoc: fakeInstall);

        Assert.NotEqual(briefcase, rocket);
        Assert.NotEqual(rocket, code);
        Assert.NotEqual(briefcase, code);
        Assert.NotEqual(code, flame);
        Assert.NotEqual(briefcase, chatGpt);

        // CustomImage mode with a valid PNG
        var customSrc = Path.Combine(dir, "custom-src.png");
        using (var bmp = new System.Drawing.Bitmap(64, 64))
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.Clear(System.Drawing.Color.Cyan);
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.Magenta);
            g.FillEllipse(brush, 10, 10, 44, 44);
            bmp.Save(customSrc, System.Drawing.Imaging.ImageFormat.Png);
        }
        var customBytes = RenderBytes("briefcase", ProfileIconStyle.CustomImage, customSrc);
        Assert.NotEqual(briefcase, customBytes);

        // Short hash determinism & EnsureBadgeIcon content-hashed cache busting
        var h1 = ProfileIconRenderer.ComputeShortHash("spec-a");
        var h2 = ProfileIconRenderer.ComputeShortHash("spec-b");
        Assert.Equal(8, h1.Length);
        Assert.NotEqual(h1, h2);

        var p = _profiles.CreateProfile("IconTest", "#FF8A5B", "briefcase", false);
        var runtime = new FakeRuntime();
        var pm = new ProfileProcessManager(_layout, _profiles, runtime, runtime, runtime, _logger);
        var icoPath1 = pm.EnsureBadgeIcon(p, forceRegenerate: true);
        Assert.Matches(@"badge-[0-9a-f]{8}\.ico$", Path.GetFileName(icoPath1));
        Assert.True(File.Exists(icoPath1));
        Assert.Equal(Path.GetFullPath(icoPath1), Path.GetFullPath(_layout.GetActiveBadgeIconPath(p.Id)));
        Assert.True(File.Exists(_layout.GetActiveBadgePngPath(p.Id)));

        var p2 = _profiles.UpdateProfile(p.Id, "IconTest", "#FF8A5B", "rocket", false);
        var icoPath2 = pm.EnsureBadgeIcon(p2);
        Assert.Matches(@"badge-[0-9a-f]{8}\.ico$", Path.GetFileName(icoPath2));
        Assert.NotEqual(Path.GetFileName(icoPath1), Path.GetFileName(icoPath2));
        Assert.Equal(Path.GetFullPath(icoPath2), Path.GetFullPath(_layout.GetActiveBadgeIconPath(p.Id)));
    }

    [Fact]
    public void ProfileService_ImportCustomIcon_ValidatesFileAndExtension()
    {
        var dir = Path.Combine(_tempRoot, "custom-icon-import");
        Directory.CreateDirectory(dir);
        var validPng = Path.Combine(dir, "avatar.png");
        using (var bmp = new System.Drawing.Bitmap(32, 32))
        {
            bmp.Save(validPng, System.Drawing.Imaging.ImageFormat.Png);
        }
        var badExt = Path.Combine(dir, "avatar.txt");
        File.WriteAllText(badExt, "not an image");
        var missing = Path.Combine(dir, "does-not-exist.png");

        var p = _profiles.CreateProfile("CustomIconUser", "#62B6FF", "sparkles", false);

        // Reject missing file and unsupported extension
        Assert.Throws<SwitcherException>(() => _profiles.ImportCustomIcon(p.Id, missing));
        Assert.Throws<SwitcherException>(() => _profiles.ImportCustomIcon(p.Id, badExt));

        // Accept valid PNG and persist filename
        var imported = _profiles.ImportCustomIcon(p.Id, validPng);
        Assert.Equal("custom-source.png", imported);
        Assert.True(File.Exists(Path.Combine(_layout.GetProfileConfigDir(p.Id), imported)));

        var updated = _profiles.UpdateProfile(
            p.Id, "CustomIconUser", "#62B6FF", "sparkles", false,
            taskbarIconStyle: ProfileIconStyle.CustomImage,
            customIconSourcePath: validPng);
        Assert.Equal(ProfileIconStyle.CustomImage, updated.TaskbarIconStyle);
        Assert.Equal("custom-source.png", updated.CustomIconPath);

        // Clearing reverts CustomImage back to ProfileSymbol
        var cleared = _profiles.UpdateProfile(
            p.Id, "CustomIconUser", "#62B6FF", "sparkles", false,
            taskbarIconStyle: ProfileIconStyle.CustomImage,
            clearCustomIcon: true);
        Assert.Null(cleared.CustomIconPath);
        Assert.Equal(ProfileIconStyle.ProfileSymbol, cleared.TaskbarIconStyle);
    }

    [Fact]
    public void ChatGptLauncher_PrefersDirectPackageExeForIsolatedProfiles()
    {
        var dir = Path.Combine(_tempRoot, "launcher-paths");
        Directory.CreateDirectory(dir);
        var directExe = Path.Combine(dir, "ChatGPT.exe");
        var aliasExe = Path.Combine(dir, "chatgpt-desktop.exe");
        File.WriteAllText(directExe, "direct");
        File.WriteAllText(aliasExe, "alias");

        var withDirect = new ChatGptInstallation(
            true, "OpenAI.Codex_26.1218.6710.0_x64__2p2nqsd0c76g0", "OpenAI.Codex_2p2nqsd0c76g0",
            "26.1218.6710.0", dir, aliasExe, directExe, aliasExe, "ExecutionAlias", null);
        Assert.Equal(directExe, ChatGptLauncher.ResolveIsolatedLaunchPath(withDirect));

        var missingDirect = withDirect with { DirectChatGptExePath = Path.Combine(dir, "missing-ChatGPT.exe") };
        Assert.Equal(aliasExe, ChatGptLauncher.ResolveIsolatedLaunchPath(missingDirect));
    }

    [Fact]
    public void AppLayout_SanitizeExeFileName_HandlesUnicodeReservedAndChatGptCollision()
    {
        Assert.Equal("WorkProfile.exe", AppLayout.SanitizeExeFileName("WorkProfile", "profile-002"));
        Assert.Equal("Рабочий аккаунт.exe", AppLayout.SanitizeExeFileName("  Рабочий   аккаунт... ", "profile-003"));
        Assert.Equal("ChatGPT-profile-004.exe", AppLayout.SanitizeExeFileName("ChatGPT", "profile-004"));
        Assert.Equal("codex-profile-005.exe", AppLayout.SanitizeExeFileName("codex", "profile-005"));
        Assert.Equal("profile-006.exe", AppLayout.SanitizeExeFileName("CON", "profile-006"));
        Assert.Equal("profile-007.exe", AppLayout.SanitizeExeFileName("///:::*?", "profile-007"));
    }

    [Fact]
    public void ProfileExecutableBuilder_JunctionAndSafeDeletePreservesTarget()
    {
        var baseDir = Path.Combine(_tempRoot, "junc-test");
        var targetDir = Path.Combine(baseDir, "target");
        var launcherDir = Path.Combine(baseDir, "launcher");
        Directory.CreateDirectory(targetDir);
        Directory.CreateDirectory(launcherDir);
        var markerFile = Path.Combine(targetDir, "keep-me.txt");
        File.WriteAllText(markerFile, "important");

        var junctionPath = Path.Combine(launcherDir, "resources");
        ProfileExecutableBuilder.CreateJunction(junctionPath, targetDir);

        Assert.True(File.Exists(Path.Combine(junctionPath, "keep-me.txt")));
        Assert.Equal("important", File.ReadAllText(Path.Combine(junctionPath, "keep-me.txt")));

        ProfileExecutableBuilder.SafeDeleteDirectory(launcherDir);

        Assert.False(Directory.Exists(launcherDir));
        Assert.True(File.Exists(markerFile));
        Assert.Equal("important", File.ReadAllText(markerFile));
    }

    [Fact]
    public void ProfileExecutableBuilder_PatchExeIcon_EmbedsCustomIconIntoPeCopy()
    {
        var detector = new PackageDetector(_layout);
        var install = detector.Detect();
        if (string.IsNullOrWhiteSpace(install.DirectChatGptExePath) || !File.Exists(install.DirectChatGptExePath))
            return;

        var dir = Path.Combine(_tempRoot, "pe-patch-test");
        Directory.CreateDirectory(dir);
        var exeCopy = Path.Combine(dir, "WorkProfileTest.exe");
        var icoPath = Path.Combine(dir, "custom.ico");
        File.Copy(install.DirectChatGptExePath, exeCopy, overwrite: true);
        ProfileIconRenderer.SaveBadgeIcon(icoPath, null, "#FF8A5B", "WorkProfile", null, "rocket", ProfileIconStyle.ProfileSymbol);

        ProfileExecutableBuilder.PatchExeIcon(exeCopy, icoPath);

        using var extracted = System.Drawing.Icon.ExtractAssociatedIcon(exeCopy);
        Assert.NotNull(extracted);
        using var bmp = extracted!.ToBitmap();
        Assert.Equal(32, bmp.Width);
        Assert.Equal(32, bmp.Height);
    }

    [Fact]
    public void TrayService_StyledMenuUsesDarkSunsetThemeAndStatusHints()
    {
        Loc.Current = AppLanguage.Ru;
        using var baseFont = TrayService.CreatePreferredFont(9.5f, System.Drawing.FontStyle.Regular);
        using var hintFont = TrayService.CreatePreferredFont(8.25f, System.Drawing.FontStyle.Regular);
        using var menu = TrayService.CreateStyledMenu(baseFont, hintFont);

        Assert.True(menu.BackColor.GetBrightness() < 0.2f);
        Assert.True(menu.ForeColor.GetBrightness() > 0.85f);
        Assert.False(menu.ShowCheckMargin);
        Assert.Equal("работает", TrayService.GetStatusHint(ProfileRuntimeStatus.Running));
        Assert.Equal("запуск…", TrayService.GetStatusHint(ProfileRuntimeStatus.Starting));
        Assert.Equal("вход", TrayService.GetStatusHint(ProfileRuntimeStatus.AuthRequired));
        Assert.Equal("ошибка", TrayService.GetStatusHint(ProfileRuntimeStatus.LaunchError));
        Assert.Null(TrayService.GetStatusHint(ProfileRuntimeStatus.NotRunning));

        var item = TrayService.CreateItem(
            "Основной ChatGPT",
            new TrayItemMeta(TrayItemKind.MainProfile, System.Drawing.Color.MediumPurple, ProfileRuntimeStatus.Running, "работает"),
            baseFont);
        Assert.Equal("работает", item.ShortcutKeyDisplayString);
        Assert.DoesNotContain("●", item.Text);
        Assert.DoesNotContain("○", item.Text);
        item.Dispose();
    }

    [Fact]
    public void CodexNotifyHookService_StripsRecursivePreviousNotifyWrapper()
    {
        var profiles = new ProfileService(_layout, _store, _logger);
        var p = profiles.CreateProfile("NotifyLoop", "#FF8A5B", "sparkles", false);
        var cfgPath = Path.Combine(_layout.GetCodexHome(p.Id), "config.toml");
        var switcherExe = @"C:\Apps\ChatGPTSwitcherQ.exe";
        var cuaExe = @"C:\Apps\OpenAI.Codex\codex-computer-use.exe";

        // Exact real-world wrapper pattern injected by codex-computer-use.exe that caused the infinite fork bomb.
        // Top-level TOML key must appear before the first [section] header.
        var wrapped =
            $"notify = [ \"{cuaExe.Replace("\\", "\\\\")}\", \"turn-ended\", \"--previous-notify\", " +
            $"\"[\\\"{switcherExe.Replace("\\", "\\\\\\\\")}\\\",\\\"--notify\\\",\\\"{p.Id}\\\"]\" ]\n";
        File.WriteAllText(cfgPath, wrapped + File.ReadAllText(cfgPath, Encoding.UTF8), new UTF8Encoding(false));

        var hooks = new CodexNotifyHookService(_layout, _logger);
        Assert.True(hooks.EnsureNotifyHook(p.Id, switcherExe, enabled: true));

        var chained = hooks.ReadChainedCommand(p.Id);
        Assert.NotNull(chained);
        Assert.Equal(2, chained!.Length);
        Assert.Equal(cuaExe, chained[0]);
        Assert.Equal("turn-ended", chained[1]);
        Assert.DoesNotContain(chained, s => s.Contains("--previous-notify", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(chained, s => s.Contains("ChatGPTSwitcherQ.exe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CodexNotifyHookService_SelfHealsPoisonedNotifyChainOnIdempotentRunAndRead()
    {
        var profiles = new ProfileService(_layout, _store, _logger);
        var p = profiles.CreateProfile("SelfHeal", "#9467E8", "code", false);
        var switcherExe = @"C:\Apps\ChatGPTSwitcherQ.exe";
        var cuaExe = @"C:\Apps\OpenAI.Codex\codex-computer-use.exe";
        var hooks = new CodexNotifyHookService(_layout, _logger);

        Assert.True(hooks.EnsureNotifyHook(p.Id, switcherExe, enabled: true));

        // Poison notify-chain.json with both --previous-notify and --previous-notify=... styles.
        var chainPath = _layout.GetNotifyChainPath(p.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(chainPath)!);
        var poisoned = JsonSerializer.Serialize(new[]
        {
            cuaExe,
            "turn-ended",
            "--previous-notify",
            $"[\"{switcherExe.Replace("\\", "\\\\")}\",\"--notify\",\"{p.Id}\"]",
            "--previous-notify=[\"C:\\\\ChatGPTSwitcherQ.exe\"]"
        });
        File.WriteAllText(chainPath, poisoned, new UTF8Encoding(false));

        // Even though config.toml already matches desiredArgs (idempotent early return), EnsureNotifyHook must heal the chain!
        Assert.False(hooks.EnsureNotifyHook(p.Id, switcherExe, enabled: true));

        var healedDisk = File.ReadAllText(chainPath, Encoding.UTF8);
        Assert.DoesNotContain("--previous-notify", healedDisk, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ChatGPTSwitcherQ.exe", healedDisk, StringComparison.OrdinalIgnoreCase);

        var chained = hooks.ReadChainedCommand(p.Id);
        Assert.NotNull(chained);
        Assert.Equal(new[] { cuaExe, "turn-ended" }, chained);

        // Fully self-referencing chain must be deleted and return null.
        File.WriteAllText(chainPath, JsonSerializer.Serialize(new[] { switcherExe, "--notify", p.Id }), new UTF8Encoding(false));
        Assert.Null(hooks.ReadChainedCommand(p.Id));
        Assert.False(File.Exists(chainPath));
    }

    [Fact]
    public void MainViewModel_DeduplicatesIdenticalNotifyTurnEventsWithinTtl()
    {
        var cache = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        var t0 = DateTimeOffset.UtcNow;
        var payload1 = "{\"type\":\"agent-turn-complete\",\"thread-id\":\"th-1\",\"turn-id\":\"turn-1\",\"last-assistant-message\":\"Done\"}";
        var payload2 = "{\"type\":\"agent-turn-complete\",\"thread-id\":\"th-1\",\"turn-id\":\"turn-2\",\"last-assistant-message\":\"Done\"}";

        var k1 = MainViewModel.BuildNotifyDedupKey("profile-002", payload1, "Ответ готов", "Done");
        var k1Dup = MainViewModel.BuildNotifyDedupKey("profile-002", payload1, "Ответ готов", "Done");
        var k2 = MainViewModel.BuildNotifyDedupKey("profile-002", payload2, "Ответ готов", "Done");

        Assert.True(MainViewModel.ShouldShowNotifyEvent(cache, k1, t0, ttlSeconds: 30));
        Assert.False(MainViewModel.ShouldShowNotifyEvent(cache, k1Dup, t0.AddSeconds(5), ttlSeconds: 30));
        Assert.True(MainViewModel.ShouldShowNotifyEvent(cache, k2, t0.AddSeconds(5), ttlSeconds: 30));
        Assert.True(MainViewModel.ShouldShowNotifyEvent(cache, k1, t0.AddSeconds(35), ttlSeconds: 30));
    }

    private static string Base64Url(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class FakeRuntime : IChatGptLauncher, IProcessInspector, IWindowController
    {
        private readonly List<ChatGptProcessInfo> _procs = new();
        private int _nextPid = 200;

        public int LaunchCount { get; private set; }
        public int TagCalls { get; private set; }
        public int DeferTagSuccessUntilAttempt { get; set; } = 1;
        public List<int> FocusedPids { get; } = new();
        public bool Incomplete { get; set; }

        public ChatGptInstallation Installation { get; private set; } = new(
            true, "OpenAI.Codex_26.1218.6710.0_x64__2p2nqsd0c76g0", "OpenAI.Codex_2p2nqsd0c76g0",
            "26.1218.6710.0", @"C:\Fake\OpenAI.Codex", @"C:\Fake\chatgpt-desktop.exe",
            @"C:\Fake\ChatGPT.exe", @"C:\Fake\chatgpt-desktop.exe", "ExecutionAlias", null);

        public void AddProcess(int pid, string? userDataDir, bool isHelper) =>
            _procs.Add(new ChatGptProcessInfo(pid, @"C:\Fake\OpenAI.Codex_26\app\ChatGPT.exe", userDataDir, isHelper, false));

        public void RefreshInstallation() { }
        public void LaunchMain(string? protocolUrl = null) => AddProcess(_nextPid++, null, false);

        public void LaunchIsolated(string codexHome, string electronDataDir, bool disableTelemetry, string? protocolUrl = null, string? overrideExePath = null)
        {
            LaunchCount++;
            AddProcess(_nextPid++, PathGuard.NormalizePath(electronDataDir), false);
        }

        public ProcessScanResult Scan() => new(_procs.ToList(), Incomplete, Incomplete ? "Simulated unreadable command line" : null);

        public bool GracefulQuit(int pid)
        {
            var target = _procs.FirstOrDefault(p => p.Pid == pid);
            if (target is null) return false;
            _procs.RemoveAll(p => p.Pid == pid || (target.NormalizedUserDataDir is not null && p.NormalizedUserDataDir == target.NormalizedUserDataDir));
            return true;
        }

        public bool BringForward(int pid)
        {
            FocusedPids.Add(pid);
            return true;
        }

        public bool TagWindowForProfile(
            int pid,
            string profileId,
            string displayName,
            string iconPath,
            string launcherExePath,
            string accentColorHex,
            bool tintBorder,
            bool renameTitle,
            bool forceRetag = false)
        {
            TagCalls++;
            return TagCalls >= DeferTagSuccessUntilAttempt;
        }

        public int? GetForegroundProcessId() => null;

        public void InvalidateProfileIcon(string profileId) { }
    }
}
