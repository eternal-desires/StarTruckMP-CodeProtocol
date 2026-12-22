#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using BepInEx;
using StarTruckMP.Client.Http;

namespace StarTruckMP.Client.Synchronization;

/// <summary>
/// Runs the dedicated server that ships with the plugin (plugins/StarTruckMP/server) so a player can
/// host from the menu. Its settings and certificate are kept in BepInEx/config/StarTruckMP-server.
/// The process is tied to the game with a job object, so it also closes if the game crashes.
/// </summary>
internal static class HostedServer
{
    private static readonly object Lock = new();
    private static readonly Queue<string> RecentLog = new();
    private static readonly Regex AnsiEscape = new(@"\x1B\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);
    private static Process? _process;
    private static IntPtr _job;

    public static bool IsRunning
    {
        get
        {
            lock (Lock) return _process is { HasExited: false };
        }
    }

    public static string? Port { get; private set; }

    public static string ExePath =>
        Path.Combine(Path.GetDirectoryName(typeof(HostedServer).Assembly.Location) ?? "", "server", "StarTruckMP.Server.exe");

    public static string DataDir => Path.Combine(Paths.ConfigPath, "StarTruckMP-server");

    public static bool IsInstalled => File.Exists(ExePath);

    public static string[] GetRecentLog()
    {
        lock (Lock) return RecentLog.ToArray();
    }

    public static bool Start(string port, int maxPlayers, out string error)
    {
        error = "";
        if (IsRunning)
        {
            if (Port == port) return true;
            Stop();
        }

        if (!IsInstalled)
        {
            error = $"The server files are missing ({ExePath}). Reinstall the mod to host a game.";
            return false;
        }

        var portNumber = ushort.Parse(port);
        if (!IsPortFree(portNumber, out var portError))
        {
            error = $"Port {port} is already in use ({portError}). Close the other server or pick another port.";
            return false;
        }

        try
        {
            Directory.CreateDirectory(DataDir);
            WriteSettings(portNumber, maxPlayers);

            var psi = new ProcessStartInfo(ExePath)
            {
                WorkingDirectory = DataDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            lock (Lock) RecentLog.Clear();

            var process = Process.Start(psi);
            if (process == null)
            {
                error = "Windows refused to start the server process.";
                return false;
            }

            TieToGame(process);
            process.OutputDataReceived += (_, e) => OnLog(e.Data, false);
            process.ErrorDataReceived += (_, e) => OnLog(e.Data, true);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            lock (Lock)
            {
                _process = process;
                Port = port;
            }
            App.Log.LogInfo($"[Host] Server started (pid {process.Id}) on port {port}, data in {DataDir}");
        }
        catch (Exception ex)
        {
            error = "Could not start the server: " + ex.Message;
            return false;
        }

        // Wait until the HTTPS API answers; the first start also creates the certificate.
        var deadline = DateTime.UtcNow.AddSeconds(45);
        using var http = HttpFactory.Create(TimeSpan.FromSeconds(3));
        while (DateTime.UtcNow < deadline)
        {
            if (!IsRunning)
            {
                var last = GetRecentLog().LastOrDefault(l => l.Length > 0) ?? "no output";
                error = $"The server stopped while starting: {last}";
                return false;
            }
            try
            {
                using var response = http.GetAsync($"https://127.0.0.1:{port}/").Result;
                if (response.IsSuccessStatusCode) return true;
            }
            catch
            {
                // not listening yet
            }
            Thread.Sleep(500);
        }

        error = "The server did not answer within 45 seconds.";
        Stop();
        return false;
    }

    public static void Stop()
    {
        lock (Lock)
        {
            try
            {
                if (_process is { HasExited: false }) _process.Kill();
            }
            catch
            {
                // already gone
            }
            _process = null;
            Port = null;
        }
    }

    /// <summary>IPv4 addresses of this PC on the local network, to tell friends on the same network.</summary>
    public static List<string> GetLanAddresses()
    {
        var result = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                foreach (var address in nic.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var text = address.Address.ToString();
                    if (text.StartsWith("169.254.")) continue;
                    result.Add(text);
                }
            }
        }
        catch
        {
            // informational only
        }
        return result;
    }

    private static void OnLog(string? line, bool isError)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        line = AnsiEscape.Replace(line, "").TrimEnd();
        lock (Lock)
        {
            RecentLog.Enqueue(line);
            while (RecentLog.Count > 40) RecentLog.Dequeue();
        }
        if (isError) App.Log.LogWarning("[Host] " + line);
        else App.Log.LogInfo("[Host] " + line);
    }

    private static bool IsPortFree(ushort port, out string reason)
    {
        reason = "";
        try
        {
            var tcp = new TcpListener(IPAddress.Any, port);
            tcp.Start();
            tcp.Stop();
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
            return true;
        }
        catch (SocketException ex)
        {
            reason = ex.SocketErrorCode.ToString();
            return false;
        }
    }

    /// <summary>
    /// Writes the rules chosen in the menu for the running server, which applies them within a second
    /// and tells every player.
    /// </summary>
    public static void UpdateRules()
    {
        if (!IsRunning || !ushort.TryParse(Port, out var port)) return;
        try
        {
            WriteSettings(port, App.HostMaxPlayers.Value);
        }
        catch (Exception ex)
        {
            App.Log.LogWarning("[Host] Could not change the server rules: " + ex.Message);
        }
    }

    private static void WriteSettings(ushort port, int maxPlayers)
    {
        var path = Path.Combine(DataDir, "server.json");
        JsonObject settings;
        try
        {
            settings = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject() : new JsonObject();
        }
        catch (JsonException)
        {
            settings = new JsonObject();
        }

        // The server matches property names case-insensitively; drop any old spelling first.
        var ours = new[] { "Port", "MaxPlayers", "Collisions", "GhostMode", "VoiceChat", "RadioAcrossSectors" };
        foreach (var key in settings.Select(kvp => kvp.Key).ToList())
            if (ours.Contains(key, StringComparer.OrdinalIgnoreCase))
                settings.Remove(key);
        settings["Port"] = port;
        settings["MaxPlayers"] = maxPlayers;
        settings["Collisions"] = App.HostCollisions.Value;
        settings["GhostMode"] = App.HostGhostMode.Value;
        settings["VoiceChat"] = App.HostVoiceChat.Value;
        settings["RadioAcrossSectors"] = App.HostRadioAcrossSectors.Value;
        File.WriteAllText(path, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    #region Job object (closes the server with the game)

    private static void TieToGame(Process process)
    {
        try
        {
            if (_job == IntPtr.Zero)
            {
                _job = CreateJobObject(IntPtr.Zero, null);
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE }
                };
                if (!SetInformationJobObject(_job, JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf(info)))
                    App.Log.LogWarning($"[Host] SetInformationJobObject failed ({Marshal.GetLastWin32Error()}).");
            }
            if (!AssignProcessToJobObject(_job, process.Handle))
                App.Log.LogWarning($"[Host] Could not tie the server to the game ({Marshal.GetLastWin32Error()}); it may keep running if the game crashes.");
        }
        catch (Exception ex)
        {
            App.Log.LogWarning("[Host] Could not tie the server to the game: " + ex.Message);
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint cbInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    #endregion
}
