using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using BepInEx;

namespace StarTruckMP.Client.Http;

public static class HttpFactory
{
    private static readonly object FileLock = new();
    private static string KnownServersPath => Path.Combine(Paths.ConfigPath, "StarTruckMP.knownservers");

    /// <summary>Set when the last request was refused because a server's certificate changed.</summary>
    public static string LastCertificateError { get; private set; }

    /// <summary>
    /// Servers usually run with the self-signed certificate they create on first start. Rather than
    /// accepting any certificate, the first one seen for a host:port is remembered and later
    /// connections must present the same one (like SSH host keys). Certificates that validate
    /// normally are always accepted. IgnoreSslValidation turns all checks off.
    /// </summary>
    public static HttpClient Create(TimeSpan? timeout = null)
    {
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (message, cert, _, errors) =>
            {
                if (errors == SslPolicyErrors.None || App.IgnoreSslValidation.Value) return true;
                if (cert == null || message.RequestUri == null) return false;
                return CheckPinned($"{message.RequestUri.Host}:{message.RequestUri.Port}", cert);
            }
        };
        return new HttpClient(handler) { Timeout = timeout ?? TimeSpan.FromSeconds(15) };
    }

    public static void ClearCertificateError() => LastCertificateError = null;

    /// <summary>Forgets the remembered certificate of a server, e.g. after it was reinstalled.</summary>
    public static void ForgetServer(string host, string port)
    {
        lock (FileLock)
        {
            var known = Load();
            if (known.Remove($"{host}:{port}".ToLowerInvariant())) Save(known);
        }
    }

    private static bool CheckPinned(string endpoint, X509Certificate2 cert)
    {
        var key = endpoint.ToLowerInvariant();
        var thumbprint = cert.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);
        lock (FileLock)
        {
            var known = Load();
            if (known.TryGetValue(key, out var pinned))
            {
                if (string.Equals(pinned, thumbprint, StringComparison.OrdinalIgnoreCase))
                {
                    LastCertificateError = null;
                    return true;
                }
                LastCertificateError = $"The certificate of {endpoint} changed since you last joined it. " +
                                       "If the server was reinstalled, use \"Forget certificate\" in the menu.";
                App.Log.LogError("[Http] " + LastCertificateError);
                return false;
            }

            known[key] = thumbprint;
            Save(known);
            LastCertificateError = null;
            App.Log.LogInfo($"[Http] Remembered the certificate of {endpoint} ({thumbprint[..16]}...).");
            return true;
        }
    }

    private static Dictionary<string, string> Load()
    {
        var result = new Dictionary<string, string>();
        if (!File.Exists(KnownServersPath)) return result;
        foreach (var line in File.ReadAllLines(KnownServersPath))
        {
            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && !parts[0].StartsWith("#")) result[parts[0]] = parts[1];
        }
        return result;
    }

    private static void Save(Dictionary<string, string> known)
    {
        var lines = new List<string> { "# host:port sha256-of-certificate, written by StarTruckMP" };
        foreach (var kvp in known) lines.Add($"{kvp.Key} {kvp.Value}");
        File.WriteAllLines(KnownServersPath, lines);
    }
}
