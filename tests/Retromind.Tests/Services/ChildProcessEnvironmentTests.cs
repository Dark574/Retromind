using System.Diagnostics;
using System.Reflection;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.LocalInstall;
using Retromind.Services.Scrapers;
using Retromind.Services.Stores.Epic.Legendary;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Gog.Auth;
using Retromind.Services.Stores.Gog.Comet;
using Retromind.Services.Stores.Itch;
using Retromind.Services.Stores.Security;
using Retromind.Tests.TestInfrastructure;
using Xunit.Abstractions;

namespace Retromind.Tests.Services;

public sealed class ChildProcessEnvironmentTests(ITestOutputHelper log)
{
    private const string Gog = "RETROMIND_GOG_CLIENT_SECRET";
    private const string Scraper = "RETROMIND_SCREENSCRAPER_DEVELOPER_PASSWORD";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly Uri Target = new("https://example.invalid/a%20b?x=1&y=2");

    private static string Marker() => Guid.NewGuid().ToString("N");

    // Like SystemFileManagerLauncherTests, resolve xdg-open only in a private test PATH.
    // The local receivers report presence bits and check results, never environment values.
    private sealed class Probe : IDisposable
    {
        internal readonly TemporaryDirectory Temp = new();
        private readonly EnvironmentVariableScope _environment;
        private readonly string? _gog;
        private readonly string? _scraper;
        internal readonly string Explicit = Marker();
        internal readonly string Host;
        internal readonly string Bin;
        internal readonly string? AppDir;
        internal readonly string Home;
        internal readonly string Config;
        internal readonly string Libraries;
        internal readonly string Plugins;
        internal readonly string SearchPath;
        internal readonly string File;
        internal readonly string Prefix;

        internal Probe(bool packaged, bool gog = true, bool scraper = true)
        {
            _gog = gog ? Marker() : null;
            _scraper = scraper ? Marker() : null;
            Host = Temp.CreateDirectory("host");
            Home = Temp.CreateDirectory("user");
            Config = Temp.CreateDirectory("config");
            Prefix = Temp.CreateDirectory("prefix");
            File = Temp.CreateFile("test file.rom");
            AppDir = packaged ? Temp.CreateDirectory("AppDir") : null;
            Bin = packaged ? Temp.CreateDirectory("AppDir", "usr", "bin") : Host;
            if (packaged) Temp.CreateDirectory("AppDir", "usr", "lib");
            SearchPath = packaged ? $"{Bin}:{Host}" : Host;
            Libraries = packaged ? $"{AppDir}/usr/lib/vlc/lib:{Temp.RootPath}" : Temp.RootPath;
            Plugins = Temp.CreateDirectory("plugins");
            _environment = new EnvironmentVariableScope(
                (Gog, _gog), (Scraper, _scraper), ("RETROMIND_SCREENSCRAPER_DEVELOPER_ID", Marker()),
                ("APPDIR", AppDir), ("APPIMAGE", packaged ? Temp.GetPath("test.AppImage") : null),
                ("HOME", Home), ("XDG_CONFIG_HOME", Config), ("PATH", SearchPath),
                ("LD_LIBRARY_PATH", Libraries), ("VLC_PLUGIN_PATH", Plugins),
                ("WINEPREFIX", null), ("PROTONPATH", null), ("STEAM_COMPAT_DATA_PATH", null),
                ("RETROMIND_PROBE", Temp.RootPath), ("PROBE_EXPECTED", Explicit),
                ("PROBE_ARGUMENT", Target.AbsoluteUri));
        }

        internal void CheckParent()
        {
            Assert.True(_gog == Environment.GetEnvironmentVariable(Gog));
            Assert.True(_scraper == Environment.GetEnvironmentVariable(Scraper));
        }

        internal string Tool(string name, string checks = ":", string after = ":", string? directory = null)
        {
            var path = Path.Combine(directory ?? Bin, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, $$"""
                #!/bin/sh
                g=absent
                s=absent
                [ -z "${RETROMIND_GOG_CLIENT_SECRET+x}" ] || g=present
                [ -z "${RETROMIND_SCREENSCRAPER_DEVELOPER_PASSWORD+x}" ] || s=present
                [ "$RETROMIND_GOG_CLIENT_SECRET" != "$PROBE_EXPECTED" ] || g=explicit
                [ "$RETROMIND_SCREENSCRAPER_DEVELOPER_PASSWORD" != "$PROBE_EXPECTED" ] || s=explicit
                ok=fail
                if {{checks}}; then ok=pass; fi
                printf '%s %s %s\n' "$g" "$s" "$ok" > "$RETROMIND_PROBE/{{name}}.result"
                {{after}}
                """);
            System.IO.File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }

        internal async Task<bool> Received(ITestOutputHelper output, string name, string expected = "absent absent")
        {
            var path = Temp.GetPath(name + ".result");
            using var timeout = new CancellationTokenSource(Timeout);
            while (!System.IO.File.Exists(path) || new FileInfo(path).Length == 0)
                await Task.Delay(10, timeout.Token);
            var result = (await System.IO.File.ReadAllTextAsync(path, timeout.Token)).Trim();
            var parts = result.Split(' ');
            Assert.True(parts.Length == 3 && parts.Take(2).All(x => x is "absent" or "present" or "explicit")
                && parts[2] is "pass" or "fail");
            output.WriteLine($"receiver {name} {result}");
            Assert.True(parts[2] == "pass", "Receiver contract failed");
            CheckParent();
            return result == expected + " pass";
        }

        public void Dispose()
        {
            _environment.Dispose();
            Temp.Dispose();
        }
    }

    private const string HostChecks = """
        [ -z "${LD_LIBRARY_PATH+x}${VLC_PLUGIN_PATH+x}" ] &&
        [ "$PATH" = "$RETROMIND_PROBE/host" ] &&
        [ "$HOME" = "$RETROMIND_PROBE/user" ] && [ "$XDG_CONFIG_HOME" = "$RETROMIND_PROBE/config" ]
        """;

    public static IEnumerable<object[]> Routes()
    {
        foreach (var packaged in new[] { false, true })
        foreach (var route in new[] { "host", "browser", "quiet", "folder", "command-uri", "command",
                     "native", "emulator", "wrappers", "wine", "proton", "umu-run", "installer", "wine-setup" })
            yield return [route, packaged];
    }

    private static ProcessStartInfo Prepare(Probe p, string route)
    {
        var launcher = new LaunchEnvironmentService();
        var opener = p.Tool("xdg-open", HostChecks + " && [ \"$#\" = 1 ] && [ \"$1\" = \"$PROBE_ARGUMENT\" ]",
            directory: p.Host);
        switch (route)
        {
            case "host":
                var host = new ProcessStartInfo(opener);
                HostProcessEnvironmentSanitizer.Sanitize(host);
                host.ArgumentList.Add(Target.AbsoluteUri);
                return host;
            case "browser": return SystemBrowserLauncher.CreateStartInfo(Target);
            case "quiet": return SystemBrowserLauncher.CreateQuietLinuxStartInfo(Target);
            case "folder":
                Environment.SetEnvironmentVariable("PROBE_ARGUMENT", p.Temp.RootPath);
                return SystemFileManagerLauncher.CreateLinuxStartInfo(p.Temp.RootPath)!;
            case "installer":
                var setup = new GogInstallerProcessService().CreateStartInfo(p.Temp.RootPath);
                setup.FileName = p.Tool(route, HostChecks + " && [ \"$PWD\" = \"$RETROMIND_PROBE\" ]");
                return setup;
            case "wine-setup":
                return EmulatorResolverHelper.BuildWineInstallStartInfo(
                    p.Tool(route, HostChecks + " && [ \"$WINEPREFIX\" = \"$RETROMIND_PROBE/prefix\" ] && [ \"$WINEDEBUG\" = -all ]"), p.Prefix);
        }

        var normal = """
            [ "$HOME" = "$RETROMIND_PROBE/user" ] && [ "$XDG_CONFIG_HOME" = "$RETROMIND_PROBE/config" ] &&
            [ "$PWD" = "$RETROMIND_PROBE" ] && [ "$LD_LIBRARY_PATH" = "$RETROMIND_PROBE" ] &&
            """;
        normal += p.AppDir == null
            ? " [ \"$VLC_PLUGIN_PATH\" = \"$RETROMIND_PROBE/plugins\" ]"
            : " [ -z \"${VLC_PLUGIN_PATH+x}\" ]";
        var item = new MediaItem("Probe") { WorkingDirectory = p.Temp.RootPath };
        if (route is "command" or "command-uri")
        {
            item.MediaType = MediaType.Command;
            var target = route == "command-uri" ? Target.AbsoluteUri :
                p.Tool(route, normal + " && [ \"$#\" = 1 ] && [ \"$1\" = 'one argument' ]");
            item.Files = [new() { Path = target }];
            item.LauncherArgs = "\"one argument\"";
            return LauncherService.PrepareCommandStartInfo(item, null, launcher).StartInfo;
        }

        EmulatorConfig? emulator = null;
        LaunchWrapper[]? wrappers = null;
        Dictionary<string, string>? overrides = null;
        item.MediaType = MediaType.Native;
        var file = p.File;
        if (route is "native" or "wrappers")
        {
            file = p.Tool(route, normal + " && [ \"$#\" = 1 ] && [ \"$1\" = 'one argument' ]");
            item.LauncherArgs = "\"one argument\"";
            if (route == "wrappers")
                wrappers = [new() { Path = p.Tool("outer", normal, "exec \"$@\"") },
                            new() { Path = p.Tool("inner", normal, "exec \"$@\"") }];
        }
        else
        {
            item.MediaType = MediaType.Emulator;
            var checks = normal + " && [ \"$#\" = 1 ] && [ \"$1\" = \"$RETROMIND_PROBE/test file.rom\" ]";
            if (route != "emulator")
            {
                var prefixKey = route == "proton" ? "STEAM_COMPAT_DATA_PATH" : "WINEPREFIX";
                overrides = new() { [prefixKey] = p.Prefix, ["PROTON_LOG"] = "1" };
                checks += $" && [ \"${prefixKey}\" = \"$RETROMIND_PROBE/prefix\" ] && [ \"$PROTON_LOG\" = 1 ]";
            }
            emulator = new() { Path = p.Tool(route, checks), Arguments = "{file}", XdgMode = EmulatorConfig.XdgOverrideMode.Inherit };
        }
        return LauncherService.PrepareNativeOrEmulatorStartInfo(item, emulator, wrappers, file, overrides,
            launcher, new WinePrefixService(p.Temp.RootPath, new())).StartInfo;
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public void Prepared(string route, bool packaged)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var p = new Probe(packaged);
        var info = Prepare(p, route);
        var e = info.Environment;
        var host = route is "host" or "browser" or "quiet" or "folder" or "command-uri" or "installer" or "wine-setup";
        Assert.Equal(route == "command" && !packaged, info.UseShellExecute);
        Assert.True(e["PATH"] == (host ? p.Host : p.SearchPath));
        Assert.True(e["HOME"] == p.Home && e["XDG_CONFIG_HOME"] == p.Config);
        Assert.True(host ? !e.ContainsKey("LD_LIBRARY_PATH") : e["LD_LIBRARY_PATH"] == p.Temp.RootPath);
        Assert.True(host || packaged ? !e.ContainsKey("VLC_PLUGIN_PATH") : e["VLC_PLUGIN_PATH"] == p.Plugins);
        p.CheckParent();
        log.WriteLine($"prepared {route} {e.ContainsKey(Gog)} {e.ContainsKey(Scraper)} shell={info.UseShellExecute}");
        Assert.False(e.ContainsKey(Gog) || e.ContainsKey(Scraper));
    }

    private static async Task Run(ProcessStartInfo info)
    {
        using var child = new LaunchProcessService().Start(info)!;
        using var timeout = new CancellationTokenSource(Timeout);
        try
        {
            await child.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
        }
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Receiver(string route, bool packaged)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var p = new Probe(packaged);
        var info = Prepare(p, route);
        if (route == "browser") Assert.True(SystemBrowserLauncher.TryOpen(Target, out _));
        else if (route == "quiet") Assert.True(await SystemBrowserLauncher.TryOpenQuietlyAsync(Target, default));
        else if (route == "folder") Assert.True(await SystemFileManagerLauncher.OpenLinuxDirectoryAsync(p.Temp.RootPath, default));
        else if (route is "installer" or "wine-setup")
            Assert.Equal(0, (await new GogInstallerProcessService().ExecuteAsync(info, _ => { })).ExitCode);
        else await Run(info);

        var clean = true;
        if (route == "wrappers")
        {
            clean &= await p.Received(log, "outer");
            clean &= await p.Received(log, "inner");
        }
        clean &= await p.Received(log, route is "host" or "browser" or "quiet" or "folder" or "command-uri" ? "xdg-open" : route);
        Assert.True(clean);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LauncherRoundTrip(bool packaged)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var p = new Probe(packaged);
        var target = p.Tool("roundtrip", "[ \"$PWD\" = \"$RETROMIND_PROBE\" ]");
        var item = new MediaItem("Probe")
        {
            MediaType = MediaType.Command, WorkingDirectory = p.Temp.RootPath, Files = [new() { Path = target }]
        };
        var launcher = new LauncherService(p.Temp.RootPath, new(), new LaunchLogService(p.Temp.GetPath("logs")));
        var result = await launcher.LaunchAsync(item, recordStatistics: false).WaitAsync(Timeout);
        Assert.True(result.IsStarted);
        Assert.True(await p.Received(log, "roundtrip"));
    }

    [Theory]
    [InlineData("winetricks", false)]
    [InlineData("winetricks", true)]
    [InlineData("installer.sh", false)]
    [InlineData("installer.sh", true)]
    public async Task LaterMerge(string route, bool independent)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var p = new Probe(false);
        var exe = p.Tool(route, HostChecks);
        var env = new Dictionary<string, string>
        {
            [Gog] = independent ? p.Explicit : Environment.GetEnvironmentVariable(Gog)!,
            [Scraper] = independent ? p.Explicit : Environment.GetEnvironmentVariable(Scraper)!
        };
        using var timeout = new CancellationTokenSource(Timeout);
        if (route == "winetricks")
        {
            var service = new WinetricksService(p.Temp.RootPath, new RecordingErrorService());
            var result = await service.RunAsync(new(p.Prefix, "probe", env, false, false, ""), _ => { }, timeout.Token);
            Assert.Equal(0, result.ExitCode);
        }
        else
        {
            var installer = new LocalGameInstaller(p.Temp.GetPath("Library"));
            await installer.RunAsync(new(LocalInstallerSource.Inspect(exe)!, LocalInstallPlatform.Linux,
                p.Temp.GetPath("destination"), "", null, Environment: env), _ => { }, timeout.Token,
                ownership: new LaunchProcessOwnership());
        }
        Assert.True(await p.Received(log, route, independent ? "explicit explicit" : "absent absent"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ControlAndParent(bool gog, bool scraper)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var p = new Probe(false, gog, scraper);
        var expected = (gog ? "present" : "absent") + (scraper ? " present" : " absent");
        await Run(new ProcessStartInfo(p.Tool("control")));
        Assert.True(await p.Received(log, "control", expected));

        var filtered = new ProcessStartInfo(p.Tool("filtered"));
        new LaunchEnvironmentService().PrepareCommand(filtered, null);
        await Run(filtered);
        var clean = await p.Received(log, "filtered");
        if (gog)
        {
            using var http = new HttpClient();
            var auth = new GogAuthService(new InMemorySecretStore(), new GogOAuthClient(http), new GogPkceService(),
                new RecordingErrorService());
            var secret = typeof(GogAuthService).GetField("_clientSecret", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.True((string?)secret!.GetValue(auth) == Environment.GetEnvironmentVariable(Gog));
        }
        if (scraper)
            Assert.True(ScreenScraperApplicationCredentials.Resolve()?.DeveloperPassword ==
                        Environment.GetEnvironmentVariable(Scraper));
        p.CheckParent();
        Assert.True(clean);
    }

    [Theory]
    [InlineData("host")]
    [InlineData("command")]
    [InlineData("fallback")]
    [InlineData("merged")]
    [InlineData("copy")]
    public async Task Overrides(string route)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var p = new Probe(true);
        var info = new ProcessStartInfo(p.Tool(route));
        var service = new LaunchEnvironmentService();
        var configured = new Dictionary<string, string> { [Gog] = p.Explicit, [Scraper] = p.Explicit };
        switch (route)
        {
            case "host": service.PrepareHostCommand(info, configured); break;
            case "command": service.PrepareCommand(info, configured); break;
            case "copy":
                service.PrepareCommand(info, new Dictionary<string, string>
                {
                    [Gog] = Environment.GetEnvironmentVariable(Gog)!,
                    [Scraper] = Environment.GetEnvironmentVariable(Scraper)!
                });
                break;
            default:
                var emulator = new EmulatorConfig();
                emulator.EnvironmentOverrides[Gog] = Marker();
                var node = new MediaNode("node") { EnvironmentOverrides = new() { [Scraper] = Marker() } };
                var item = new MediaItem("item") { EnvironmentOverrides = configured };
                var merged = route == "merged"
                    ? LaunchInheritanceResolver.ResolveEnvironmentOverrides(new(), emulator, node, [node], configured, null)
                    : null;
                service.PrepareNativeOrEmulator(info, item, emulator, merged);
                break;
        }
        await Run(info);
        Assert.True(await p.Received(log, route, route == "copy" ? "absent absent" : "explicit explicit"));
    }

    public static IEnumerable<object[]> Helpers()
    {
        foreach (var packaged in new[] { false, true })
        foreach (var route in new[] { "document", "legendary", "comet", "worker", "ffplay", "sidplayfp", "sound", "winetricks" })
            yield return [route, packaged];
        yield return ["archive", true];
    }

    [Theory]
    [MemberData(nameof(Helpers))]
    public async Task HelperReceiver(string route, bool packaged)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var p = new Probe(packaged);
        using var timeout = new CancellationTokenSource(Timeout);
        var token = timeout.Token;
        var name = route;
        var runtime = packaged
            ? "[ \"$LD_LIBRARY_PATH\" = \"$APPDIR/usr/lib:$APPDIR/usr/lib/vlc/lib:$RETROMIND_PROBE\" ]"
            : "[ \"$LD_LIBRARY_PATH\" = \"$RETROMIND_PROBE\" ]";
        switch (route)
        {
            case "document":
                name = "xdg-open";
                p.Tool(name, HostChecks + " && [ \"$#\" = 1 ] && [ \"$1\" = \"$RETROMIND_PROBE/test file.rom\" ]", directory: p.Host);
                new DocumentService().OpenDocument(p.File);
                break;
            case "legendary":
                p.Tool(name, runtime + """
                     && [ -z "${VLC_PLUGIN_PATH+x}" ] && [ "$BROWSER" = true ] &&
                    [ "$LEGENDARY_CONFIG_PATH" = "$RETROMIND_PROBE/config" ] && [ "$1" = probe ]
                    """, "printf ok", packaged ? p.Bin : Path.GetDirectoryName(LegendaryExecutableResolver.GetManagedExecutablePath(p.Temp.RootPath)));
                var runner = new LegendaryCliProcessRunner(
                    new LegendaryExecutableResolver(p.Temp.RootPath, p.Bin, p.AppDir, null), p.Config);
                var result = await runner.RunAsync(new LegendaryCliCommand("probe", ["probe"], Timeout,
                    SuppressBrowserLaunch: true), token);
                Assert.Equal(0, result.ExitCode);
                Assert.True(result.StandardOutput.Trim() == "ok");
                break;
            case "comet":
                p.Tool(name, runtime + """
                     && [ -z "${VLC_PLUGIN_PATH+x}" ] && [ "$COMET_IDLE_WAIT" = 1 ] &&
                    [ "$PWD" = "$RETROMIND_PROBE/comet" ] && [ "$XDG_CONFIG_HOME" = "$PWD/config" ] &&
                    [ "$XDG_DATA_HOME" = "$PWD/data" ] && [ "$XDG_CACHE_HOME" = "$PWD/cache" ] &&
                    [ "$1" = --credentials-stdin ] && [ "$2" = --quit ]
                    """, """
                    /bin/cat >/dev/null
                    printf 'Listening on port 9977\n'
                    exec /bin/sleep 15
                    """);
                var comet = new CometProcessRunner(new CometExecutableResolver(p.Bin, p.AppDir),
                    p.Temp.GetPath("comet"), Timeout);
                await using (var session = await comet.StartAsync(new(Marker(), Marker(), Marker(), Marker()), token))
                    Assert.False(session.HasExited);
                break;
            case "worker":
                var exe = p.Tool(name, "[ \"$1\" = probe ] && ! read -r line");
                using (var worker = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Retromind"))
                {
                    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                    ArgumentList = { DownloadProcessLifetime.WorkerArgument, exe, "probe" }
                })!)
                {
                    try { await worker.WaitForExitAsync(token); }
                    finally
                    {
                        worker.StandardInput.Close();
                        if (!worker.HasExited) await worker.WaitForExitAsync().WaitAsync(Timeout);
                    }
                    Assert.Equal(0, worker.ExitCode);
                }
                break;
            case "archive":
                name = "retromind-itch-archive";
                p.Tool(name, """
                    [ "$LD_LIBRARY_PATH" = "$APPDIR/usr/lib/vlc/lib:$RETROMIND_PROBE" ] &&
                    [ "$VLC_PLUGIN_PATH" = "$RETROMIND_PROBE/plugins" ] && [ "$2" = 7z ] && [ -r "$3" ]
                    """, "printf ok");
                using (var file = File.OpenRead(p.File))
                using (var archive = ItchArchiveReader.Open(ItchArchiveFormat.SevenZip, file, token))
                {
                    using var reader = new StreamReader(archive.Output);
                    Assert.True(await reader.ReadToEndAsync(token) == "ok");
                    archive.Complete();
                }
                break;
            case "winetricks":
                p.Tool(name, HostChecks + " && [ \"$1\" = probe ] && [ -n \"$WINEPREFIX\" ]", directory: p.Host);
                var service = new WinetricksService(p.Temp.RootPath, new RecordingErrorService());
                var status = await service.RunAsync(new(p.Prefix, "probe", new Dictionary<string, string>(),
                    false, false, ""), _ => { }, token);
                Assert.Equal(0, status.ExitCode);
                break;
            default:
                name = route == "sound" ? "ffplay" : route;
                p.Tool(name, runtime + " && [ \"$VLC_PLUGIN_PATH\" = \"$RETROMIND_PROBE/plugins\" ]");
                var media = p.Temp.CreateFile(route == "sidplayfp" ? "track.sid" : "track.wav");
                if (route == "sound") new SoundEffectService().PlaySound(media);
                else await new AudioService(new RecordingErrorService()).PlayMusicAsync(media);
                break;
        }
        Assert.True(await p.Received(log, name));
    }

    [Fact]
    public async Task ButlerKeepsItsPrivateAllowList()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var p = new Probe(true);
        using var workspace = new ItchHostState(p.Temp.GetPath("state"), p.Temp.GetPath("portable")).Open();
        workspace.PrepareSession();
        var check = """
            [ -z "${RETROMIND_GOG_CLIENT_SECRET+x}${RETROMIND_SCREENSCRAPER_DEVELOPER_PASSWORD+x}${RETROMIND_PROBE+x}" ] &&
            [ "$HOME" = "$PWD" ] && [ "$XDG_DATA_HOME" = "$PWD/data" ] &&
            [ "$PATH" = /usr/bin:/bin ] || exit 47
            """;
        void Write(string name, string command)
        {
            var path = Path.Combine(p.Bin, name);
            File.WriteAllText(path, "#!/bin/sh\n" + check + "\n" + command);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Write("retromind-butler-launch", "shift; exec \"$@\"");
        Write("butler", $$"""
            read -r request || exit 48
            printf '%s\n' '{"jsonrpc":"2.0","id":1,"result":{"version":"v{{ItchButler.Version}}"} }'
            """);
        using var timeout = new CancellationTokenSource(Timeout);
        await using var butler = await ItchButler.StartAsync(workspace, timeout.Token);
        p.CheckParent();
    }

    [Fact]
    public async Task AppRunKeepsCredentialsForRetromindOnly()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var p = new Probe(true);
        var entry = Path.Combine(p.AppDir!, "AppRun");
        File.Copy(AppImageScriptFixture.ScriptPath("AppRun"), entry);
        foreach (var tool in new[] { "readlink", "dirname" })
            p.Tool(tool, after: $"exec /usr/bin/{tool} \"$@\"", directory: p.Host);
        p.Tool("Retromind", """
            [ "$1" = 'one argument' ] && [ "$HOME" = "$RETROMIND_PROBE/user" ] &&
            [ "$VLC_PLUGIN_PATH" = "$APPDIR/usr/lib/vlc/vlc/plugins" ] &&
            [ "$PATH" = "$APPDIR/usr/bin:$RETROMIND_PROBE/host" ]
            """);

        var info = new ProcessStartInfo("/bin/sh") { ArgumentList = { entry, "one argument" } };
        info.Environment["PATH"] = p.Host;
        await Run(info);
        var clean = await p.Received(log, "readlink");
        clean &= await p.Received(log, "dirname");
        Assert.True(await p.Received(log, "Retromind", "present present"));
        Assert.True(clean);
    }
}
