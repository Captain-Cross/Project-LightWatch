// File: Project-LightWatch-App/tests/LightWatch.Core.Tests/CoreServicesTests.cs
// Purpose: Automated xUnit v3 verification suite for LightWatch.Core (.NET 10 LTS x64),
//          covering 20 end-to-end core tests across WFP, Cloud Feeds, Relays, Hotkeys,
//          LocalHistoryService, Party v2 Locks, Party Server Prediction, and Discord Recap.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LightWatch.Core.Audio;
using LightWatch.Core.Diagnostics;
using LightWatch.Core.Models;
using LightWatch.Core.Native;
using LightWatch.Core.Network;
using LightWatch.Core.Privacy;
using LightWatch.Core.Squad;
using LightWatch.Core.Storage;
using Xunit;

namespace LightWatch.Core.Tests;

public sealed class CoreServicesTests
{
    private static ServerDatabase CreateSeedDb() => new()
    {
        DbVersion = "2026.11.28-test",
        Datacenters =
        [
            new DatacenterEntry
            {
                Code = "gsg1",
                DisplayName = "Singapore (SEA)",
                RegionGroup = "Asia-Pacific",
                CountryCode = "sg",
                Provider = "Google Cloud Platform",
                Asn = "AS15169",
                CidrsV4 = ["34.124.128.0/17"]
            },
            new DatacenterEntry
            {
                Code = "gtk1",
                DisplayName = "Tokyo (Japan)",
                RegionGroup = "Asia-Pacific",
                CountryCode = "jp",
                Provider = "Google Cloud Platform",
                Asn = "AS15169",
                CidrsV4 = ["34.84.0.0/16", "136.110.109.0/24"]
            },
            new DatacenterEntry
            {
                Code = "gmec2",
                DisplayName = "Dammam (Middle East)",
                RegionGroup = "Middle East",
                CountryCode = "sa",
                Provider = "Google Cloud Platform",
                Asn = "AS15169",
                CidrsV4 = ["34.166.0.0/16"]
            },
            new DatacenterEntry
            {
                Code = "mes1",
                DisplayName = "Bahrain (Middle East - AWS)",
                RegionGroup = "Middle East",
                CountryCode = "bh",
                Provider = "Amazon Web Services",
                Asn = "AS16509",
                CidrsV4 = ["15.184.0.0/16"]
            }
        ]
    };

    [Fact]
    public void CidrResolver_MatchesKnownSubnets_AndFlagsUnmappedSpillover()
    {
        ServerDatabase db = CreateSeedDb();

        ResolvedDatacenterInfo known = OwEtwMatchMonitor.ResolveIpToDatacenter("136.110.109.191", db);
        Assert.False(known.IsUnmappedIp);
        Assert.Equal("gtk1", known.DatacenterCode);

        ResolvedDatacenterInfo unknown = OwEtwMatchMonitor.ResolveIpToDatacenter("198.51.100.42", db);
        Assert.True(unknown.IsUnmappedIp);
        Assert.Equal("UNKNOWN", unknown.DatacenterCode);
    }

    [Fact]
    public void PrivacySanitizer_EnforcesHardcodedMinHopFloor_AndRedactsRawTransitIps()
    {
        var rawCache = new Dictionary<string, RawTracerouteRecord>
        {
            ["test_trace"] = new RawTracerouteRecord
            {
                TargetKey = "test_trace",
                TargetHostOrIp = "34.124.128.1",
                Hops =
                [
                    new TraceHop { HopNumber = 1, HopIp = "192.168.1.1", RttMs = 1 },
                    new TraceHop { HopNumber = 2, HopIp = "100.64.12.1", RttMs = 4 },
                    new TraceHop { HopNumber = 3, HopIp = "10.20.30.1", RttMs = 8 },
                    new TraceHop { HopNumber = 4, HopIp = "122.160.1.1", RttMs = 12 },
                    new TraceHop { HopNumber = 5, HopIp = "142.250.160.1", RttMs = 45 }
                ]
            }
        };

        SanitizedTelemetryBundle bundle = PrivacySanitizer.BuildSanitizedBundle(
            dbVersion: "2026.11.28-test",
            estimatedRegionGroup: "Asia-Pacific",
            matchHistory: [],
            rawTraceCache: rawCache,
            configuredStripHops: 1,
            enableDnsAsnLookup: false);

        string json = JsonSerializer.Serialize(bundle);

        Assert.Equal(PrivacySanitizer.HardcodedMinStripHops, bundle.PrivacyGuarantees.InitialHopsStripped);
        Assert.DoesNotContain("192.168.1.1", json);
        Assert.DoesNotContain("100.64.12.1", json);
        Assert.DoesNotContain("122.160.1.1", json);
        Assert.DoesNotContain("142.250.160.1", json);

        Assert.True(PrivacySanitizer.AuditSerializedJson(json).Passed);

        string poisoned = $"{{\"user\":\"{Environment.UserName}\",\"lan\":\"192.168.1.50\"}}";
        PrivacyAuditResult poisonAudit = PrivacySanitizer.AuditSerializedJson(poisoned);
        Assert.False(poisonAudit.Passed);
        Assert.NotEmpty(poisonAudit.Violations);
    }

    [Fact]
    public void TelemetrySealer_RoundTripsEcdhP256Envelope_AndRejectsTampering()
    {
        using var maintainerKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        string pubSpkiB64 = Convert.ToBase64String(maintainerKey.ExportSubjectPublicKeyInfo());
        byte[] privPkcs8 = maintainerKey.ExportPkcs8PrivateKey();

        const string originalJson = "{\"db_version\":\"2026.11.28\",\"matches\":[]}";
        SealedTelemetryEnvelope sealedEnv = TelemetrySealer.SealPayload(originalJson, pubSpkiB64);

        Assert.Equal(originalJson, TelemetrySealer.UnsealPayload(sealedEnv, privPkcs8));

        byte[] badCipher = Convert.FromBase64String(sealedEnv.Ciphertext);
        badCipher[0] ^= 0xFF;
        var tampered = new SealedTelemetryEnvelope
        {
            EnvelopeVersion = sealedEnv.EnvelopeVersion,
            EphemeralPubSpki = sealedEnv.EphemeralPubSpki,
            Iv = sealedEnv.Iv,
            Ciphertext = Convert.ToBase64String(badCipher),
            MacSha256 = sealedEnv.MacSha256
        };

        Assert.Throws<CryptographicException>(() => TelemetrySealer.UnsealPayload(tampered, privPkcs8));
    }

    [Fact]
    public void ServerDatabaseService_VerifiesDetachedEcdsaSignature()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string pubSpkiB64 = Convert.ToBase64String(signingKey.ExportSubjectPublicKeyInfo());

        byte[] payload = Encoding.UTF8.GetBytes("{\"db_version\":\"2026.11.28\"}");
        string sigB64 = Convert.ToBase64String(signingKey.SignData(payload, HashAlgorithmName.SHA256));

        Assert.True(ServerDatabaseService.VerifyDetachedEcdsaSignature(payload, sigB64, pubSpkiB64));
        Assert.False(ServerDatabaseService.VerifyDetachedEcdsaSignature(Encoding.UTF8.GetBytes("{\"tampered\":true}"), sigB64, pubSpkiB64));
    }

    [Fact]
    public void SquadConfigCodec_RoundTripsUri_AndEnforcesSixPlayerCap()
    {
        ServerDatabase db = CreateSeedDb();
        var leader = new SquadConfigCodec();
        SquadShareResult share = leader.CreateShareCode(db.DbVersion, ["gmec2", "gsg1"], "Lead");

        var mate = new SquadConfigCodec();
        SquadImportResult imported = mate.ImportShareCode(share.ShareUri, db, "Mate2");

        Assert.Equal(share.RoomId, imported.RoomId);
        Assert.Equal(["gmec2", "gsg1"], imported.BlockedCodes);

        for (int slot = 3; slot <= 6; slot++)
        {
            Assert.True(mate.AddTeammate($"Mate{slot}").Added);
        }

        SquadAddMemberResult overflow = mate.AddTeammate("Mate7_Overflow");
        Assert.False(overflow.Added);
        Assert.Equal(SquadConfigCodec.MaxSquadSize, overflow.SquadCount);
    }

    [Fact]
    public void SmartForceResolver_HandlesAllThreeServerStatesAccurately()
    {
        ServerDatabase db = CreateSeedDb();

        var allDefault = new Dictionary<string, ServerSelectionState>();
        Assert.Empty(ServerDatabaseService.ComputeEffectiveBlockedCodes(db, allDefault));

        var redOnly = new Dictionary<string, ServerSelectionState> { ["gmec2"] = ServerSelectionState.Blocked };
        Assert.Equal(["gmec2"], ServerDatabaseService.ComputeEffectiveBlockedCodes(db, redOnly));

        var greenForce = new Dictionary<string, ServerSelectionState> { ["gtk1"] = ServerSelectionState.Preferred };
        List<string> forcedBlocks = ServerDatabaseService.ComputeEffectiveBlockedCodes(db, greenForce);
        Assert.Contains("gsg1", forcedBlocks);
        Assert.Contains("gmec2", forcedBlocks);
        Assert.Contains("mes1", forcedBlocks);
        Assert.DoesNotContain("gtk1", forcedBlocks);
    }

    [Fact]
    public void HotkeyListener_EnforcesNewIpContextGate_AndNumpadParity()
    {
        using var listener = new RawInputHotkeyListener();

        string? modeAction = listener.EvaluateMatch(0x62, leftCtrl: true, rightCtrl: false, leftAlt: false, rightAlt: false, shift: true);
        Assert.Equal("MODE_QUICKPLAY", modeAction);

        listener.IsNewIpPromptActive = false;
        Assert.Null(listener.EvaluateMatch(0x61, leftCtrl: true, rightCtrl: false, leftAlt: true, rightAlt: false, shift: false));

        listener.IsNewIpPromptActive = true;
        Assert.Equal("NEW_IP_TAG_1", listener.EvaluateMatch(0x61, leftCtrl: true, rightCtrl: false, leftAlt: true, rightAlt: false, shift: false));
        Assert.Equal("NEW_IP_NONE", listener.EvaluateMatch(RawInputHotkeyListener.VK_DOWN, leftCtrl: true, rightCtrl: false, leftAlt: true, rightAlt: false, shift: false));

        listener.IsNewIpPromptActive = false;
        Assert.Equal("PROFILE_1", listener.EvaluateMatch(0x61, leftCtrl: false, rightCtrl: true, leftAlt: false, rightAlt: true, shift: false));
    }

    [Fact]
    public void AppSettings_InitializesThreeCustomizableProfiles()
    {
        var settings = new AppSettings();
        Assert.Equal(3, settings.Profiles.Count);
        Assert.Equal(1, settings.Profiles[0].Slot);
        Assert.Equal(2, settings.Profiles[1].Slot);
        Assert.Equal(3, settings.Profiles[2].Slot);
    }

    [Fact]
    public void AudioCueService_ScalesPcm16WavSamplesCleanly()
    {
        byte[] wav = new byte[48];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BitConverter.GetBytes(40).CopyTo(wav, 4);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(wav, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(wav, 12);
        BitConverter.GetBytes(16).CopyTo(wav, 16);
        BitConverter.GetBytes((short)1).CopyTo(wav, 20);
        BitConverter.GetBytes((short)1).CopyTo(wav, 22);
        BitConverter.GetBytes(44100).CopyTo(wav, 24);
        BitConverter.GetBytes(88200).CopyTo(wav, 28);
        BitConverter.GetBytes((short)2).CopyTo(wav, 32);
        BitConverter.GetBytes((short)16).CopyTo(wav, 34);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BitConverter.GetBytes(4).CopyTo(wav, 40);
        BitConverter.GetBytes((short)10000).CopyTo(wav, 44);
        BitConverter.GetBytes((short)-10000).CopyTo(wav, 46);

        byte[] half = AudioCueService.ScalePcm16Wav(wav, 0.5);
        Assert.Equal(5000, BitConverter.ToInt16(half, 44));
        Assert.Equal(-5000, BitConverter.ToInt16(half, 46));
    }

    [Fact]
    public void CloudRangeSyncService_ParsesGcpAndAwsFeeds_AndResolves13611043148ToGsg1()
    {
        const string sampleGcp = """
        {
          "syncToken": "20261128",
          "prefixes": [
            { "ipv4Prefix": "136.110.0.0/18", "scope": "asia-southeast1" },
            { "ipv4Prefix": "35.221.64.0/18", "scope": "asia-northeast1" }
          ]
        }
        """;

        const string sampleAws = """
        {
          "syncToken": "20261128",
          "prefixes": [
            { "ip_prefix": "157.175.0.0/16", "region": "me-south-1", "service": "EC2" },
            { "ip_prefix": "99.99.0.0/16", "region": "me-south-1", "service": "CLOUDFRONT" }
          ]
        }
        """;

        ServerDatabase db = CreateSeedDb();
        CloudRangesCacheDocument parsed = CloudRangeSyncService.ParseFeeds(sampleGcp, sampleAws);
        CloudRangeSyncService.MergeCacheIntoDatabase(db, parsed);

        ResolvedDatacenterInfo sgSpillover = OwEtwMatchMonitor.ResolveIpToDatacenter("136.110.43.148", db);
        Assert.False(sgSpillover.IsUnmappedIp);
        Assert.Equal("gsg1", sgSpillover.DatacenterCode);

        ResolvedDatacenterInfo bh = OwEtwMatchMonitor.ResolveIpToDatacenter("157.175.12.5", db);
        Assert.Equal("mes1", bh.DatacenterCode);
        Assert.True(OwEtwMatchMonitor.ResolveIpToDatacenter("99.99.1.1", db).IsUnmappedIp);
    }

    [Fact]
    public void CidrResolver_UsesLongestPrefixMatch_OverBroaderSubnets()
    {
        ServerDatabase db = CreateSeedDb();
        db.Datacenters.First(d => d.Code == "gsg1").CidrsV4.Add("136.110.0.0/16");

        ResolvedDatacenterInfo specificTokyo = OwEtwMatchMonitor.ResolveIpToDatacenter("136.110.109.191", db);
        Assert.Equal("gtk1", specificTokyo.DatacenterCode);
        Assert.Equal("136.110.109.0/24", specificTokyo.MatchedCidr);

        ResolvedDatacenterInfo broaderSingapore = OwEtwMatchMonitor.ResolveIpToDatacenter("136.110.43.148", db);
        Assert.Equal("gsg1", broaderSingapore.DatacenterCode);
    }

    [Fact]
    public void BlizzardRelayService_IdentifiesAs57976Relays_AndDecodesEquinixPtrs()
    {
        ServerDatabase db = CreateSeedDb();

        Assert.True(BlizzardRelayService.IsBlizzardRelayIp("137.221.77.181"));
        ResolvedDatacenterInfo relayMatch = OwEtwMatchMonitor.ResolveIpToDatacenter("137.221.77.181", db);
        Assert.Equal("RELAY", relayMatch.DatacenterCode);
        Assert.Equal("AS57976", relayMatch.Asn);

        RelayFacilityInfo ams = BlizzardRelayService.DecodePtrHostname("137.221.78.97", "ec04-eqam1.as57976.net");
        Assert.Equal("ams1", ams.DatacenterCode);
        Assert.Equal("eqam1", ams.EquinixCode);

        RelayFacilityInfo sg = BlizzardRelayService.DecodePtrHostname("137.221.112.97", "ae1-br01-eqsg2.as57976.net");
        Assert.Equal("gsg1", sg.DatacenterCode);

        RelayFacilityInfo jp = BlizzardRelayService.DecodePtrHostname("137.221.81.10", "ec01-eqty2.as57976.net");
        Assert.Equal("gtk1", jp.DatacenterCode);
    }

    [Fact]
    public void BlizzardRelayService_StrictContainmentReturnsPrimaryRelayCidrOnlyWhenBlocking()
    {
        Assert.Empty(BlizzardRelayService.GetStrictRelayContainmentCidrs(strictRelayContainment: false, hasAnyBlockedDatacenters: true));
        Assert.Empty(BlizzardRelayService.GetStrictRelayContainmentCidrs(strictRelayContainment: true, hasAnyBlockedDatacenters: false));

        string[] contained = BlizzardRelayService.GetStrictRelayContainmentCidrs(strictRelayContainment: true, hasAnyBlockedDatacenters: true);
        Assert.Equal([BlizzardRelayService.PrimaryRelayCidr], contained);
    }

    [Fact]
    public void WfpController_DeduplicateAndOptimizeCidrs_PrunesCoveredSubnetsAndWildcards()
    {
        string[] input =
        [
            "0.0.0.0/0",
            "137.221.78.0/24",
            "137.221.64.0/18",
            "137.221.64.0/18",
            "34.124.128.0/17",
            "34.124.140.0/24",
            "2600:1900::/32",
            "2600:1900:4000::/48"
        ];

        string[] optimized = WfpController.DeduplicateAndOptimizeCidrs(input);

        Assert.Equal(3, optimized.Length);
        Assert.Contains("137.221.64.0/18", optimized);
        Assert.Contains("34.124.128.0/17", optimized);
        Assert.Contains("2600:1900::/32", optimized);
        Assert.DoesNotContain("0.0.0.0/0", optimized);
        Assert.DoesNotContain("137.221.78.0/24", optimized);
    }

    [Fact]
    public void LiveLogService_EnforcesRingBufferCapacity_AndCategoryFilter()
    {
        var logs = new LiveLogService(capacity: 100);
        for (int i = 0; i < 120; i++)
        {
            logs.Log(i % 2 == 0 ? "WFP" : "Match", $"Entry {i}");
        }

        Assert.Equal(100, logs.Count);
        Assert.Equal(50, logs.GetSnapshot("WFP").Length);
        Assert.Equal(50, logs.GetSnapshot("Match").Length);
        Assert.Contains("Entry 119", logs.ExportPlainText("Match"));
    }

    [Fact]
    public void ResourceGuardService_SelectsCorrectRamBudgetFor32GbAnd24GbSystems()
    {
        Assert.Equal(150, ResourceGuardService.ComputeTargetRamMb(32.0));
        Assert.Equal(150, ResourceGuardService.ComputeTargetRamMb(64.0));
        Assert.Equal(120, ResourceGuardService.ComputeTargetRamMb(24.0));
        Assert.Equal(120, ResourceGuardService.ComputeTargetRamMb(16.0));
    }

    // -------------------------------------------------------------------------
    // Phase 2.3 Final Tests: Local History, Party v2 Locks, Prediction, Recap
    // -------------------------------------------------------------------------
    [Fact]
    public void LocalHistoryService_PersistsAndReloadsIndefiniteMatchesAndParties()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"lw_hist_{Guid.NewGuid():N}.json");
        try
        {
            var svc = new LocalHistoryService(tempFile);
            svc.UpsertMatch(new MatchRecord { MatchId = "m1", DetectedDatacenter = "gsg1", DisplayName = "Singapore", GameModeTag = "Competitive" });
            svc.UpsertPartySession(new TeamUpHistoryEntry { RoomId = "ABCD1234", Teammates = [new MatchTeammate { DisplayName = "Alex" }] });

            var reloaded = new LocalHistoryService(tempFile);
            Assert.Equal(1, reloaded.TotalMatchCount);
            Assert.Equal(1, reloaded.TotalPartyCount);
            Assert.Equal("gsg1", reloaded.GetAllMatchesNewestFirst()[0].DetectedDatacenter);
            Assert.Equal("ABCD1234", reloaded.GetAllPartiesNewestFirst()[0].RoomId);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void SquadConfigCodec_EnforcesPasscodeAndAnimalLocks_AndExposesPublicFlag()
    {
        ServerDatabase db = CreateSeedDb();
        var leader = new SquadConfigCodec();

        // Passcode Lock
        SquadShareResult passShare = leader.CreateShareCode(
            db.DbVersion, ["gmec2"], "Lead",
            lockMode: PartyLockMode.Passcode, lockSecret: "OVERWATCH", allowPublicLinkOnRequest: true);

        SquadCodeInspection passInspect = SquadConfigCodec.InspectShareCode(passShare.ShareCode);
        Assert.True(passInspect.Valid);
        Assert.Equal(PartyLockMode.Passcode, passInspect.LockMode);
        Assert.True(passInspect.AllowPublicLinkOnRequest);

        var mate = new SquadConfigCodec();
        Assert.Throws<UnauthorizedAccessException>(() => mate.ImportShareCode(passShare.ShareCode, db, "Mate", unlockSecret: "WRONG"));
        SquadImportResult unlocked = mate.ImportShareCode(passShare.ShareCode, db, "Mate", unlockSecret: "overwatch");
        Assert.Equal(["gmec2"], unlocked.BlockedCodes);

        // Animal Picture Lock
        SquadShareResult animalShare = leader.CreateShareCode(
            db.DbVersion, ["mes1"], "Lead",
            lockMode: PartyLockMode.AnimalPicture, lockSecret: "owl");

        Assert.Throws<UnauthorizedAccessException>(() => mate.ImportShareCode(animalShare.ShareCode, db, "Mate", unlockSecret: "fox"));
        SquadImportResult animalUnlocked = mate.ImportShareCode(animalShare.ShareCode, db, "Mate", unlockSecret: "owl");
        Assert.Equal(["mes1"], animalUnlocked.BlockedCodes);
    }

    [Fact]
    public void SquadConfigCodec_PredictPartyMatchServer_BalancesAvgAndWorstPlayerPing()
    {
        ServerDatabase db = CreateSeedDb();
        var party = new SquadConfigCodec();

        // Leader in India: gsg1=75ms, gtk1=145ms, gmec2=150ms
        party.CreateShareCode(db.DbVersion, ["gmec2"], "Leader",
            leaderPings: new Dictionary<string, double> { ["gsg1"] = 75, ["gtk1"] = 145, ["gmec2"] = 150 });

        // Friend in Japan: gsg1=90ms, gtk1=18ms, gmec2=220ms
        party.AddTeammate("JapanMate", pingSnapshot: new Dictionary<string, double> { ["gsg1"] = 90, ["gtk1"] = 18, ["gmec2"] = 220 });

        // gsg1: avg=82.5, max=90 -> 0.6*82.5 + 0.4*90 = 85.5
        // gtk1: avg=81.5, max=145 -> 0.6*81.5 + 0.4*145 = 106.9
        // Matchmaker favors Singapore because worst-player ping is dramatically fairer!
        PartyServerPrediction? pred = party.PredictPartyMatchServer(db, ["gmec2"]);
        Assert.NotNull(pred);
        Assert.Equal("gsg1", pred.DatacenterCode);
        Assert.Equal(2, pred.PlayersSampled);
    }

    [Fact]
    public void DiscordRecapFormatter_ProducesReadableMarkdownForMatchesAndRules()
    {
        ServerDatabase db = CreateSeedDb();
        var states = new Dictionary<string, ServerSelectionState> { ["gsg1"] = ServerSelectionState.Preferred };
        var matches = new List<MatchRecord>
        {
            new() { DetectedDatacenter = "gsg1", DisplayName = "Singapore (SEA)", GameModeTag = "Competitive", DurationSeconds = 720 }
        };

        string recap = DiscordRecapFormatter.FormatSessionRecap(matches, "Session Recap", db, states);
        Assert.Contains("LightWatch Session Recap", recap);
        Assert.Contains("GSG1", recap);
        Assert.Contains("Singapore", recap);
    }
}