// File: Project-LightWatch-App/src/LightWatch.Core/Squad/ISquadRelayClient.cs
// Purpose: Pluggable squad-sync & Phase 3 Discord zero-OAuth relay contract.
//          Ships with OfflineSquadRelayClient for zero-server Phase 2 builds; when
//          Deno Deploy / Cloudflare WebSockets + discord.py are deployed later, swap
//          in the live WebSocket implementation without touching any UI or WFP code.

namespace LightWatch.Core.Squad;

public sealed record SquadPanicSignal(
    string RoomId,
    string TriggeredByCallsign,
    DateTime TimestampUtc);

public sealed record DiscordBindResult(
    bool Bound,
    string? Callsign,
    string? Message);

public interface ISquadRelayClient : IAsyncDisposable
{
    bool IsConnected { get; }
    string TransportMode { get; } // OFFLINE | WEBSOCKET_E2EE

    /// <summary>
    /// Fires when ANY synced teammate presses Panic Disconnect so every member's
    /// local WfpController flushes filters simultaneously before a comp penalty hits.
    /// </summary>
    event Action<SquadPanicSignal>? RemotePanicReceived;

    /// <summary>
    /// Fires when a teammate joins or leaves the live 6-player squad room.
    /// </summary>
    event Action<IReadOnlyList<SquadMember>>? RosterUpdated;

    Task ConnectToRoomAsync(string roomId, string shareCode, string localCallsign, CancellationToken ct = default);
    Task BroadcastPanicAsync(string roomId, string triggeredByCallsign, CancellationToken ct = default);
    Task<DiscordBindResult> RedeemDiscordBindCodeAsync(string oneTimeBindCode, CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);
}

/// <summary>
/// Default zero-server implementation used during local/offline Phase 2 operation.
/// </summary>
public sealed class OfflineSquadRelayClient : ISquadRelayClient
{
    public bool IsConnected => false;
    public string TransportMode => "OFFLINE";

    public event Action<SquadPanicSignal>? RemotePanicReceived { add { } remove { } }
    public event Action<IReadOnlyList<SquadMember>>? RosterUpdated { add { } remove { } }

    public Task ConnectToRoomAsync(string roomId, string shareCode, string localCallsign, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task BroadcastPanicAsync(string roomId, string triggeredByCallsign, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task<DiscordBindResult> RedeemDiscordBindCodeAsync(string oneTimeBindCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(oneTimeBindCode) ||
            !oneTimeBindCode.Trim().StartsWith("LW-BIND-", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new DiscordBindResult(false, null, "Invalid code format. Expected LW-BIND-XXXX-XXXX from /lw bind."));
        }

        return Task.FromResult(new DiscordBindResult(
            false,
            null,
            "Phase 3 live relay is not connected yet. Code format is valid and ready once the discord.py relay endpoint is configured."));
    }

    public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}