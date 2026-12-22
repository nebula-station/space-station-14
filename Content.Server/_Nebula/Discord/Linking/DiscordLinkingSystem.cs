// SPDX-FileCopyrightText: 2026 Lytheriia
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using System.Threading.Tasks;
using Content.Server._Nebula.Administration;
using Content.Server.Players.PlayTimeTracking;
using Content.Shared._Nebula.Discord.Linking;
using Content.Shared._Nebula.Roles;
using Robust.Server.Player;
using Robust.Shared.Enums;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server._Nebula.Discord.Linking;

public sealed partial class DiscordLinkingSystem : EntitySystem
{
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private NebulaServerApi _nebulaServerApi = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private PlayTimeTrackingManager _tracking = default!;

    private readonly Dictionary<NetUserId, LinkStatus> _cachedPlayers = new();
    private readonly HashSet<ICommonSession> _refreshingPlayers = new();
    private static readonly TimeSpan RecheckDelay = TimeSpan.FromSeconds(5);
    private TimeSpan _nextRefresh;

    public override void Initialize()
    {
        IoCManager.Resolve<DiscordLinkingManager>();

        SubscribeNetworkEvent<VerifyStatusRequest>(OnVerifyStatusRequest);
        _playerManager.PlayerStatusChanged += OnPlayerStatusChanged;

        base.Initialize();
    }

    public override void Shutdown()
    {
        base.Shutdown();

        _playerManager.PlayerStatusChanged -= OnPlayerStatusChanged;
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var now = _timing.RealTime;
        if (now < _nextRefresh)
            return;

        _nextRefresh = now + RecheckDelay;
        foreach (var session in _playerManager.Sessions.Where(IsConnected).ToArray())
            _ = RefreshPlayer(session);
    }

    private void OnVerifyStatusRequest(VerifyStatusRequest msg, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (IsConnected(session))
            SendStatus(session);
    }

    private void SendStatus(ICommonSession session)
    {
        RaiseNetworkEvent(new VerifyStatusResponse { Verified = IsUserLinked(session.UserId) }, session);
    }

    private async Task RefreshPlayer(ICommonSession session)
    {
        if (!_refreshingPlayers.Add(session))
            return;

        try
        {
            var status = await _nebulaServerApi.GetLinkedUserDataOrNull(session.UserId);
            if (!IsConnected(session))
                return;

            var previous = GetCachedUserInfo(session.UserId);
            // Keep the known link during an API outage and suspend its playtime access.
            status ??= new LinkStatus { Linked = previous.Linked, DiscordId = previous.DiscordId };
            _cachedPlayers[session.UserId] = status;

            if (previous.Linked != status.Linked)
                SendStatus(session);

            if (previous.PlaytimeAccess != status.PlaytimeAccess)
                _tracking.QueueSendTimers(session);
        }
        finally
        {
            _refreshingPlayers.Remove(session);
        }
    }

    private static bool IsConnected(ICommonSession session)
    {
        return session.Status is SessionStatus.Connected or SessionStatus.InGame;
    }

    private async void OnPlayerStatusChanged(object? sender, SessionStatusEventArgs args)
    {
        switch (args.NewStatus)
        {
            case SessionStatus.Connected:
                await RefreshPlayer(args.Session);
                break;
            case SessionStatus.Disconnected:
                _cachedPlayers.Remove(args.Session.UserId);
                break;
        }
    }

    public void ForceUpdateUserData(NetUserId userId)
    {
        if (_playerManager.TryGetSessionById(userId, out var session))
            _ = RefreshPlayer(session);
    }

    private LinkStatus GetCachedUserInfo(NetUserId userId)
    {
        return _cachedPlayers.GetValueOrDefault(userId) ?? new LinkStatus();
    }

    public PlaytimeAccess GetPlaytimeAccess(NetUserId userId) => GetCachedUserInfo(userId).PlaytimeAccess;

    public bool IsUserLinked(NetUserId userId)
    {
        return GetCachedUserInfo(userId).Linked;
    }

    public bool IsUserVerified(NetUserId userId) => IsUserLinked(userId);
}
