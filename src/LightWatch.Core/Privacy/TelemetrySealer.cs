// File: Project-LightWatch-App/src/LightWatch.Core/Privacy/TelemetrySealer.cs
// Purpose: Optional ECDH P-256 telemetry sealing + transparent Inspect-Before-Sending local
//          export and pre-filled GitHub Issue URL builder targeting Captain-Cross/Project-LightWatch.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LightWatch.Core.Models;

namespace LightWatch.Core.Privacy;

public sealed class SealedTelemetryEnvelope
{
    [JsonPropertyName("envelope_version")] public string EnvelopeVersion { get; init; } = "LW-E2EE-P256-V2";
    [JsonPropertyName("ephemeral_pub_spki")] public string EphemeralPubSpki { get; init; } = string.Empty;
    [JsonPropertyName("iv")] public string Iv { get; init; } = string.Empty;
    [JsonPropertyName("ciphertext")] public string Ciphertext { get; init; } = string.Empty;
    [JsonPropertyName("mac_sha256")] public string MacSha256 { get; init; } = string.Empty;
}

public sealed record TelemetryExportResult(
    bool Exported,
    bool AuditPassed,
    IReadOnlyList<string> AuditViolations,
    bool IsEncrypted,
    string? SavedPath,
    string? GitHubIssueUrl,
    string? PlainSanitizedJson);

public static partial class TelemetrySealer
{
    public const string DefaultGitHubRepoUrl = "https://github.com/Captain-Cross/Project-LightWatch";

    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    [GeneratedRegex(@"^https://raw\.githubusercontent\.com/([^/]+/[^/]+)/", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex RawGitHubRepoRegex();

    public static SealedTelemetryEnvelope SealPayload(string sanitizedJson, string recipientPublicKeySpkiBase64)
    {
        byte[] recipientSpki = Convert.FromBase64String(recipientPublicKeySpkiBase64.Trim());

        using var recipient = ECDiffieHellman.Create();
        recipient.ImportSubjectPublicKeyInfo(recipientSpki, out _);

        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] sharedSecret = ephemeral.DeriveKeyFromHash(recipient.PublicKey, HashAlgorithmName.SHA256);
        byte[] ephemeralSpki = ephemeral.ExportSubjectPublicKeyInfo();

        DeriveSessionKeys(sharedSecret, out byte[] encKey, out byte[] macKey);

        using var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = encKey;
        aes.GenerateIV();

        byte[] plainBytes = Encoding.UTF8.GetBytes(sanitizedJson);
        byte[] cipherBytes;
        using (ICryptoTransform enc = aes.CreateEncryptor())
        {
            cipherBytes = enc.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
        }

        byte[] macTag = ComputeEnvelopeMac(macKey, ephemeralSpki, aes.IV, cipherBytes);

        return new SealedTelemetryEnvelope
        {
            EphemeralPubSpki = Convert.ToBase64String(ephemeralSpki),
            Iv = Convert.ToBase64String(aes.IV),
            Ciphertext = Convert.ToBase64String(cipherBytes),
            MacSha256 = Convert.ToBase64String(macTag)
        };
    }

    public static string UnsealPayload(SealedTelemetryEnvelope envelope, byte[] recipientPrivateKeyPkcs8)
    {
        byte[] ephemeralSpki = Convert.FromBase64String(envelope.EphemeralPubSpki);
        byte[] iv = Convert.FromBase64String(envelope.Iv);
        byte[] cipherBytes = Convert.FromBase64String(envelope.Ciphertext);
        byte[] providedMac = Convert.FromBase64String(envelope.MacSha256);

        using var recipient = ECDiffieHellman.Create();
        recipient.ImportPkcs8PrivateKey(recipientPrivateKeyPkcs8, out _);

        using var ephemeralPub = ECDiffieHellman.Create();
        ephemeralPub.ImportSubjectPublicKeyInfo(ephemeralSpki, out _);

        byte[] sharedSecret = recipient.DeriveKeyFromHash(ephemeralPub.PublicKey, HashAlgorithmName.SHA256);
        DeriveSessionKeys(sharedSecret, out byte[] encKey, out byte[] macKey);

        byte[] expectedMac = ComputeEnvelopeMac(macKey, ephemeralSpki, iv, cipherBytes);
        if (!CryptographicOperations.FixedTimeEquals(expectedMac, providedMac))
        {
            throw new CryptographicException("Telemetry envelope HMAC verification failed (tampered or wrong key).");
        }

        using var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = encKey;
        aes.IV = iv;

        using ICryptoTransform dec = aes.CreateDecryptor();
        byte[] plainBytes = dec.TransformFinalBlock(cipherBytes, 0, cipherBytes.Length);
        return Encoding.UTF8.GetString(plainBytes);
    }

    public static TelemetryExportResult ExportAuditedReport(
        string exportDirectory,
        AppSettings settings,
        string dbVersion,
        string estimatedRegionGroup,
        IEnumerable<MatchRecord>? matchHistory,
        IReadOnlyDictionary<string, RawTracerouteRecord>? rawTraceCache,
        string? userPublicIpToStrip = null,
        bool enableDnsAsnLookup = true)
    {
        SanitizedTelemetryBundle bundle = PrivacySanitizer.BuildSanitizedBundle(
            dbVersion,
            estimatedRegionGroup,
            matchHistory,
            rawTraceCache,
            settings.StripTracerouteInitialHops,
            userPublicIpToStrip,
            enableDnsAsnLookup);

        string sanitizedJson = JsonSerializer.Serialize(bundle, PrettyJson);

        PrivacyAuditResult audit = PrivacySanitizer.AuditSerializedJson(sanitizedJson, userPublicIpToStrip);
        if (!audit.Passed)
        {
            return new TelemetryExportResult(false, false, audit.Violations, false, null, null, null);
        }

        bool isEncrypted = false;
        string finalPayload = sanitizedJson;
        if (!string.IsNullOrWhiteSpace(settings.TelemetrySealedBoxPubKeyB64) &&
            !settings.TelemetrySealedBoxPubKeyB64.StartsWith("REPLACE_WITH_", StringComparison.OrdinalIgnoreCase))
        {
            SealedTelemetryEnvelope envelope = SealPayload(sanitizedJson, settings.TelemetrySealedBoxPubKeyB64);
            finalPayload = JsonSerializer.Serialize(envelope, PrettyJson);
            isEncrypted = true;
        }

        Directory.CreateDirectory(exportDirectory);
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        string savedPath = Path.Combine(exportDirectory, $"lw_telemetry_{stamp}.json");
        File.WriteAllText(savedPath, finalPayload, Encoding.UTF8);

        string repoBaseUrl = DefaultGitHubRepoUrl;
        Match repoMatch = RawGitHubRepoRegex().Match(settings.RemoteDbUrl ?? string.Empty);
        if (repoMatch.Success && !repoMatch.Groups[1].Value.Contains("YOUR-ORG", StringComparison.OrdinalIgnoreCase))
        {
            repoBaseUrl = $"https://github.com/{repoMatch.Groups[1].Value}";
        }

        string title = $"[Telemetry] {estimatedRegionGroup} | {bundle.Matches.Count} match(es) | DB {dbVersion}";
        string body = finalPayload.Length <= 4200
            ? $"### Project LightWatch Audited Telemetry Report\n\nPrivacy audit passed locally (hops 1-{bundle.PrivacyGuarantees.InitialHopsStripped} stripped, ASN-only paths, zero PII).\n\n```json\n{finalPayload}\n```"
            : $"### Project LightWatch Audited Telemetry Report\n\nPayload exceeded browser URL length limit ({finalPayload.Length} chars). Attach or paste local file:\n`{savedPath}`";

        string issueUrl = $"{repoBaseUrl}/issues/new?labels=telemetry&title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(body)}";

        return new TelemetryExportResult(true, true, [], isEncrypted, savedPath, issueUrl, sanitizedJson);
    }

    private static void DeriveSessionKeys(byte[] sharedSecret, out byte[] encKey, out byte[] macKey)
    {
        byte[] encPrefix = Encoding.UTF8.GetBytes("LW-SEAL-ENC-V2");
        byte[] macPrefix = Encoding.UTF8.GetBytes("LW-SEAL-MAC-V2");

        byte[] encSeed = new byte[encPrefix.Length + sharedSecret.Length];
        Buffer.BlockCopy(encPrefix, 0, encSeed, 0, encPrefix.Length);
        Buffer.BlockCopy(sharedSecret, 0, encSeed, encPrefix.Length, sharedSecret.Length);

        byte[] macSeed = new byte[macPrefix.Length + sharedSecret.Length];
        Buffer.BlockCopy(macPrefix, 0, macSeed, 0, macPrefix.Length);
        Buffer.BlockCopy(sharedSecret, 0, macSeed, macPrefix.Length, sharedSecret.Length);

        encKey = SHA256.HashData(encSeed);
        macKey = SHA256.HashData(macSeed);
    }

    private static byte[] ComputeEnvelopeMac(byte[] macKey, byte[] ephemeralSpki, byte[] iv, byte[] ciphertext)
    {
        byte[] combined = new byte[ephemeralSpki.Length + iv.Length + ciphertext.Length];
        Buffer.BlockCopy(ephemeralSpki, 0, combined, 0, ephemeralSpki.Length);
        Buffer.BlockCopy(iv, 0, combined, ephemeralSpki.Length, iv.Length);
        Buffer.BlockCopy(ciphertext, 0, combined, ephemeralSpki.Length + iv.Length, ciphertext.Length);
        return HMACSHA256.HashData(macKey, combined);
    }
}