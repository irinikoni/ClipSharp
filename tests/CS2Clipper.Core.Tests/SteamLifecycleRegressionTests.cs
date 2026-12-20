using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using CS2Clipper.Core.Steam;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class SteamLifecycleRegressionTests
{
    [Fact]
    public void QrCompletion_PersistsNewCredentialsAndInvalidatesOlderLogons()
    {
        var tmp = NewTempDirectory();
        try
        {
            var secrets = new SecretStore(Path.Combine(tmp, "secrets.dat"));
            using var manager = new SteamSessionManager(secrets);
            var oldVersion = GetLifecycleVersion(manager);
            const ulong sid = 76561198012345678UL;
            var token = MakeJwt(sid);

            InvokeAsync(manager, "CompleteQrLogin", oldVersion, "new-user", token);

            Assert.Equal(oldVersion + 1, GetLifecycleVersion(manager));
            Assert.Equal(token, secrets.Load().SteamRefreshToken);
            Assert.Equal("new-user", secrets.Load().SteamUsername);
            Assert.True(manager.QrState.LoggedIn);
            Assert.Equal((ulong?)sid, manager.QrState.SteamId64);

            // A completion carrying the pre-QR epoch must now fail without replacing either
            // the newly saved credentials or the newer signed-in UI state.
            Assert.Throws<OperationCanceledException>(() =>
                InvokeAsync(manager, "CompleteQrLogin", oldVersion, "stale-user", MakeJwt(1UL)));
            Assert.Equal(token, secrets.Load().SteamRefreshToken);
            Assert.Equal("new-user", manager.QrState.AccountName);
            Assert.True(manager.QrState.LoggedIn);
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void StaleQrCompletion_CannotOverwriteSignedOutStateOrCredentials()
    {
        var tmp = NewTempDirectory();
        try
        {
            var secrets = new SecretStore(Path.Combine(tmp, "secrets.dat"));
            using var manager = new SteamSessionManager(secrets);
            var staleVersion = GetLifecycleVersion(manager);
            manager.Logout();
            Assert.Equal("Signed out", manager.QrState.Message);

            Assert.Throws<OperationCanceledException>(() =>
                InvokeAsync(manager, "CompleteQrLogin", staleVersion, "stale-user", MakeJwt(2UL)));

            var update = Assert.Throws<TargetInvocationException>(() =>
                Invoke(manager, "SetQrIfCurrent", staleVersion,
                    new QrLoginState(true, false, null, null, null, "stale QR", null)));
            Assert.IsType<OperationCanceledException>(update.InnerException);

            // The catch path is also generation-checked and must be a no-op after Logout.
            Invoke(manager, "SetQrErrorIfCurrent", staleVersion, new InvalidOperationException("late network failure"));

            Assert.Equal("Signed out", manager.QrState.Message);
            Assert.False(manager.QrState.Running);
            Assert.Null(manager.QrState.Error);
            Assert.Null(secrets.Load().SteamRefreshToken);
            Assert.Null(secrets.Load().SteamUsername);
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void QrCompletion_AccountSwitchDetachesAndClosesPreviousConnection()
    {
        var tmp = NewTempDirectory();
        try
        {
            var secrets = new SecretStore(Path.Combine(tmp, "secrets.dat"));
            using var manager = new SteamSessionManager(secrets);
            using var socket = new ClientWebSocket();
            var context = CreateContext(socket);
            SetPublishedConnection(manager, context);

            InvokeAsync(manager, "CompleteQrLogin", GetLifecycleVersion(manager),
                "new-user", MakeJwt(76561198012345678UL));

            Assert.Null(GetPublishedConnection(manager));
            Assert.True(IsClosed(context));
            Assert.Equal("new-user", secrets.Load().SteamUsername);
            Assert.True(manager.QrState.LoggedIn);
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void QrCompletion_SameAccountTokenRefreshKeepsLoggedOnConnection()
    {
        var tmp = NewTempDirectory();
        try
        {
            const ulong sid = 76561198012345678UL;
            var secrets = new SecretStore(Path.Combine(tmp, "secrets.dat"));
            secrets.Save(new SecretPayload { SteamUsername = "old-user", SteamRefreshToken = MakeJwt(sid) });
            using var manager = new SteamSessionManager(secrets);
            using var socket = new ClientWebSocket();
            var context = CreateContext(socket);
            SetPublishedConnection(manager, context);
            var refreshedToken = MakeJwt(sid, "refreshed");

            InvokeAsync(manager, "CompleteQrLogin", GetLifecycleVersion(manager), "new-user", refreshedToken);

            Assert.Same(context, GetPublishedConnection(manager));
            Assert.False(IsClosed(context));
            Assert.Equal(refreshedToken, secrets.Load().SteamRefreshToken);
            Assert.Equal("new-user", secrets.Load().SteamUsername);

            // Clean up the retained test generation without invoking the background Logout path.
            SetPublishedConnection(manager, null);
            InvokeAsync(manager, "TeardownConnectionAsync", context);
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void LogoutDuringAccountSwitchDrain_PreservesSignedOutAndDoesNotSaveQrCredentials()
    {
        var tmp = NewTempDirectory();
        try
        {
            var secrets = new SecretStore(Path.Combine(tmp, "secrets.dat"));
            secrets.Save(new SecretPayload { SteamUsername = "old-user", SteamRefreshToken = MakeJwt(1UL) });
            using var manager = new SteamSessionManager(secrets);
            using var socket = new ClientWebSocket();
            var context = CreateContext(socket);
            var worker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ContextType.GetField("ReceiveTask")!.SetValue(context, worker.Task);
            SetPublishedConnection(manager, context);
            var version = GetLifecycleVersion(manager);

            var completion = InvokeAsyncTask(manager, "CompleteQrLogin", version, "new-user", MakeJwt(2UL));
            Assert.True(SpinWait.SpinUntil(() => IsClosed(context), TimeSpan.FromSeconds(1)),
                "QR completion did not reach the connection drain.");

            manager.Logout();
            worker.SetResult(true);

            Assert.Throws<OperationCanceledException>(() => completion.GetAwaiter().GetResult());
            Assert.Equal("Signed out", manager.QrState.Message);
            Assert.False(manager.QrState.LoggedIn);
            Assert.Null(GetPublishedConnection(manager));
            Assert.Null(secrets.Load().SteamRefreshToken);
            Assert.Null(secrets.Load().SteamUsername);
        }
        finally { DeleteTempDirectory(tmp); }
    }

    private static Type ContextType =>
        typeof(SteamSessionManager).GetNestedType("ConnectionContext", BindingFlags.NonPublic)!;

    private static object CreateContext(ClientWebSocket socket)
    {
        var context = Activator.CreateInstance(
            ContextType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: new object[] { 1L, socket },
            culture: null)!;
        ContextType.GetField("LoggedOn")!.SetValue(context, true);
        return context;
    }

    private static bool IsClosed(object context) =>
        (bool)ContextType.GetProperty("IsClosed")!.GetValue(context)!;

    private static object? GetPublishedConnection(SteamSessionManager manager) =>
        typeof(SteamSessionManager)
            .GetField("_conn", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager);

    private static void SetPublishedConnection(SteamSessionManager manager, object? context) =>
        typeof(SteamSessionManager)
            .GetField("_conn", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, context);

    private static long GetLifecycleVersion(SteamSessionManager manager) =>
        (long)typeof(SteamSessionManager)
            .GetField("_lifecycleVersion", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;

    private static object? Invoke(SteamSessionManager manager, string method, params object?[] args) =>
        typeof(SteamSessionManager)
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(manager, args);

    private static Task InvokeAsyncTask(SteamSessionManager manager, string method, params object?[] args) =>
        (Task)Invoke(manager, method, args)!;

    private static void InvokeAsync(SteamSessionManager manager, string method, params object?[] args) =>
        InvokeAsyncTask(manager, method, args).GetAwaiter().GetResult();

    private static string MakeJwt(ulong sid, string signature = "sig")
    {
        static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{Encode("{\"alg\":\"EdDSA\"}")}.{Encode($"{{\"sub\":\"{sid}\"}}")}.{signature}";
    }

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"cs2steam_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }
}
