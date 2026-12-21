using System.Runtime.InteropServices;
using System.Text.Json;
using ClipSharp.Core.Config;
using ClipSharp.Core.Data;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Diagnostics;
using ClipSharp.Core.Steam;
using ClipSharp.Core.Suite;
using ClipSharp.Core.Win32;

namespace ClipSharp.App;

internal static class Program
{
    [DllImport("ole32.dll")]
    private static extern int OleInitialize(IntPtr pvReserved);

    [DllImport("ole32.dll")]
    private static extern void OleUninitialize();

    [STAThread]
    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            // Last-resort logging must never itself throw while the process is dying.
            try
            {
                if (e.ExceptionObject is Exception ex)
                    AppLog.Error("Unhandled domain exception", ex);
                else
                    AppLog.Error($"Unhandled domain error: {e.ExceptionObject}");
            }
            catch { }
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            // Fire-and-forget task failures (e.g. IPC dispatch) are otherwise completely silent.
            try { AppLog.Error("Unobserved task exception", e.Exception); }
            catch { }
        };

        NativeBootstrap.Init();

        // Native AOT end-to-end self-test CLI
        if (args.Length >= 2 && args[0] == "--selftest-demo")
            return RunSelfTest(string.Join(" ", args[1..]));

        bool startBackground = args.Any(a => string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase));
        var cliAction = CliActionParser.Parse(args);
        if (cliAction != null) startBackground = false;

        _ = OleInitialize(IntPtr.Zero);
        try
        {
            using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ClipSharp_ShowWindow");
            using var actionReadyEvent = new EventWaitHandle(false, EventResetMode.AutoReset, SuiteProtocol.ClipActionReadyEventName);
            using var mutex = new Mutex(initiallyOwned: true, @"Local\ClipSharp_SingleInstance", out bool createdNew);
            if (!createdNew)
            {
                if (cliAction != null)
                {
                    SuiteBridge.WriteSelfPendingAction(cliAction);
                    SuiteBridge.SignalActionReady(SuiteProtocol.ClipActionReadyEventName);
                }
                if (!startBackground)
                {
                    showEvent.Set();
                    NativeMethods.FocusExistingWindow("ClipSharp");
                }
                return 0;
            }

            bool recovered = SafeConfigGuard.RecoverIfStale();
            _ = ClipSharp.Core.Archive.GameInfoOverlayGuard.RecoverIfStale();
            AppLog.Info($"ClipSharp AOT starting (configRecovered={recovered}, background={startBackground})");

            using var win = new MainWindow(
                recoveredConfigWarning: recovered,
                startHidden: startBackground,
                showWindowEvent: showEvent,
                actionReadyEvent: actionReadyEvent,
                initialSuiteAction: cliAction);
            return win.Run();
        }
        finally
        {
            OleUninitialize();
        }
    }

    private static int RunSelfTest(string demoPath)
    {
        try
        {
            // 1. JSON source-gen round-trip
            var s = new AppSettings { Fps = 120, SmartTrim = true };
            var json = JsonSerializer.Serialize(s, CoreJsonContext.Default.AppSettings);
            var s2 = JsonSerializer.Deserialize(json, CoreJsonContext.Default.AppSettings);
            if (s2?.Fps != 120) throw new InvalidOperationException("CoreJsonContext round-trip failed.");

            // 2. QR SVG encoder
            var qr = QrSvgEncoder.EncodeToSvgDataUri("https://s.team/q/1/1234567890123456789");
            if (!qr.StartsWith("data:image/svg+xml;base64,")) throw new InvalidOperationException("QrSvgEncoder failed.");

            // 3. Google.Protobuf GC codec round-trip
            var gcReq = new ClipSharp.Core.Steam.CMsgGCCStrike15_v2_MatchListRequestFullGameInfo { MatchId = 123, OutcomeId = 456, Token = 789 };
            var gcDec = ClipSharp.Core.Steam.CMsgGCCStrike15_v2_MatchListRequestFullGameInfo.Decode(gcReq.Encode());
            if (gcDec.MatchId != 123 || gcDec.Token != 789) throw new InvalidOperationException("GC codec round-trip failed.");

            // 4. SQLite native e_sqlite3.dll
            var tmpDb = Path.Combine(Path.GetTempPath(), $"cs2aot_selftest_{Guid.NewGuid():N}.db");
            try
            {
                using var ledger = new MatchLedgerStore(tmpDb);
                ledger.UpsertAccount(76561198000000001UL, 1, "selftest", "CSGO-AAAAA-BBBBB-CCCCC-DDDDD-EEEEE");
                if (ledger.GetLastShareCode(76561198000000001UL) == null)
                    throw new InvalidOperationException("SQLite round-trip failed.");
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                try { File.Delete(tmpDb); } catch { }
            }

            // 5. DemoFile.Game.Cs live parse
            var analyzer = new DemoAnalyzer();
            var match = analyzer.ParseAsync(demoPath).GetAwaiter().GetResult();
            Console.WriteLine($"SELFTEST_OK map={match.MapName} players={match.Players.Count} rounds={match.Rounds.Count} proto={match.NetworkProtocol} qrlen={qr.Length}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SELFTEST_FAIL: {ex}");
            return 1;
        }
    }
}

/// <summary>
/// Never-throwing wrapper over <see cref="AppLog"/> for use at native callback boundaries
/// (WndProc, WebView2 COM handlers): a managed exception escaping a reverse P/Invoke is a
/// process-killing failfast under Native AOT, and a throwing logger must not cause one either.
/// </summary>
internal static class SafeLog
{
    public static void Error(string context, Exception ex)
    {
        try { AppLog.Error(context, ex); }
        catch { }
    }

    public static void Error(string message)
    {
        try { AppLog.Error(message); }
        catch { }
    }

    public static void Warn(string message)
    {
        try { AppLog.Warn(message); }
        catch { }
    }
}
