#nullable enable
using System;
using System.Threading;

namespace StarTruckMP.Client.Synchronization;

public enum SessionState
{
    Offline,
    StartingServer,
    Authenticating,
    WaitingForWorld,
    Connecting,
    Connected,
    Failed
}

/// <summary>
/// What the player asked for (join a server, host one, leave) and how far it got.
/// The network thread and the auth thread do the work and report back here; the menu reads it.
/// </summary>
public static class MultiplayerSession
{
    private static int _generation;
    private static volatile SessionState _state = SessionState.Offline;
    private static volatile string _status = "Not connected";
    private static volatile string? _error;
    private static volatile bool _wantsConnection;

    public static SessionState State => _state;
    public static string Status => _status;
    /// <summary>Why the last attempt stopped for good (wrong version, certificate changed...).</summary>
    public static string? Error => _error;
    public static bool WantsConnection => _wantsConnection;

    /// <summary>Changes whenever the player joins, leaves or switches servers; background loops started for an older value stop.</summary>
    public static int Generation => Volatile.Read(ref _generation);

    /// <summary>Starts authentication with the configured server (Steam or Xbox). Set by the plugin.</summary>
    public static Action? Authenticate;

    /// <summary>The player's Steam name, filled in during Steam authentication.</summary>
    public static volatile string? PlatformName;

    public static string LocalName
    {
        get
        {
            var configured = App.PlayerName.Value?.Trim();
            if (!string.IsNullOrEmpty(configured)) return configured;
            return string.IsNullOrWhiteSpace(PlatformName) ? "Trucker" : PlatformName!;
        }
    }

    public static string ServerLabel => $"{App.ServerAddress.Value}:{App.ServerPort.Value}";

    public static void Join(string address, string port)
    {
        address = address.Trim();
        port = port.Trim();
        if (address.Length == 0 || !ushort.TryParse(port, out _))
        {
            SetFailed("Enter a server address and a port number (1-65535).");
            return;
        }

        App.ServerAddress.Value = address;
        App.ServerPort.Value = port;
        App.Config.Save();

        Interlocked.Increment(ref _generation);
        _error = null;
        Http.HttpFactory.ClearCertificateError();
        PlayerState.Token = "";
        PlayerState.ServerPublicKey = null;
        _wantsConnection = true;
        SetState(SessionState.Authenticating, $"Signing in to {ServerLabel}...");
        App.Log.LogInfo($"[Session] Joining {ServerLabel}");

        if (Authenticate == null)
            SetFailed("No sign-in method available (Steam is not running?).");
        else
            Authenticate();
    }

    /// <summary>Leaves the server. Hosting keeps running until <see cref="StopHosting"/>.</summary>
    public static void Leave(string status = "Not connected")
    {
        Interlocked.Increment(ref _generation);
        _wantsConnection = false;
        PlayerState.Token = "";
        PlayerState.ServerPublicKey = null;
        SetState(SessionState.Offline, status);
        App.Log.LogInfo("[Session] Left the server");
    }

    /// <summary>Stops trying: the error needs the player's attention (wrong version, bad address...).</summary>
    public static void SetFailed(string error)
    {
        Interlocked.Increment(ref _generation);
        _wantsConnection = false;
        PlayerState.Token = "";
        _error = error;
        SetState(SessionState.Failed, error);
        App.Log.LogError("[Session] " + error);
    }

    public static void Host(string port, int maxPlayers)
    {
        if (!ushort.TryParse(port.Trim(), out _))
        {
            SetFailed("Enter a port number (1-65535) to host on.");
            return;
        }

        App.HostPort.Value = port.Trim();
        App.HostMaxPlayers.Value = Math.Clamp(maxPlayers, 1, 64);
        App.Config.Save();

        var generation = Interlocked.Increment(ref _generation);
        _error = null;
        SetState(SessionState.StartingServer, $"Starting server on port {port}...");
        Plugin.StartAttachedThread(() =>
        {
            if (!HostedServer.Start(App.HostPort.Value, App.HostMaxPlayers.Value, out var error))
            {
                if (Generation == generation) SetFailed(error);
                return;
            }
            if (Generation == generation) Join("127.0.0.1", App.HostPort.Value);
        });
    }

    public static void StopHosting()
    {
        Leave();
        HostedServer.Stop();
    }

    internal static void SetState(SessionState state, string status)
    {
        _state = state;
        _status = status;
    }
}
