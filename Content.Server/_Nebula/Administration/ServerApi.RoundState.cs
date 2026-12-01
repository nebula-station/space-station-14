// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Content.Server._Nebula.Administration.Systems;
using Content.Server.GameTicking;
using Content.Shared._Nebula.CCVar;
using Content.Shared.Administration;
using Content.Shared.CCVar;
using Robust.Server.ServerStatus;

namespace Content.Server.Administration;

public sealed partial class ServerApi
{
    private const string RoundStatePath = "/admin_assist/round_state";

    private const int RoundStateMaxTrackedAddresses = 4096;

    private static readonly TimeSpan RoundStateCacheTime = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RoundStateRateLimitPeriod = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RoundStateMainThreadTimeout = TimeSpan.FromSeconds(5);

    private readonly object _roundStateLock = new();
    private readonly Dictionary<IPAddress, int> _roundStateFailures = new();
    private int _roundStateAccepted;
    private long _roundStateWindowStart = Stopwatch.GetTimestamp();
    private RoundStateResponse? _roundStateCache;
    private long _roundStateCachedAt;
    private Task<RoundStateResponse>? _roundStateInFlight;
    private bool _roundStateTokenReuseLogged;

    private void InitializeRoundState()
    {
        _statusHost.AddHandler(async context =>
        {
            if (context.RequestMethod != HttpMethod.Get || context.Url.AbsolutePath != RoundStatePath)
                return false;

            if (!await CheckRoundStateAccess(context))
                return RoundStateEnabled();

            RoundStateResponse state;
            try
            {
                state = await GetRoundState().WaitAsync(RoundStateMainThreadTimeout);
            }
            catch (TimeoutException)
            {
                await RespondError(
                    context,
                    ErrorCode.BadRequest,
                    HttpStatusCode.ServiceUnavailable,
                    "Server is busy");
                return true;
            }

            await context.RespondJsonAsync(state);
            return true;
        });
    }

    private bool RoundStateEnabled()
    {
        var token = _config.GetCVar(NCCVars.AdminAssistRoundStateToken);
        if (token == string.Empty)
            return false;

        if (token != _token)
            return true;

        if (!_roundStateTokenReuseLogged)
        {
            _roundStateTokenReuseLogged = true;
            _sawmill.Error(
                $"{NCCVars.AdminAssistRoundStateToken.Name} is the same as the admin API token, the round state API stays off until it is changed.");
        }

        return false;
    }

    private async Task<bool> CheckRoundStateAccess(IStatusHandlerContext context)
    {
        if (!RoundStateEnabled())
            return false;

        context.ResponseHeaders["Cache-Control"] = "no-store";

        var authorized = RoundStateTokenMatches(context, _config.GetCVar(NCCVars.AdminAssistRoundStateToken));
        if (!RoundStateTryCountRequest(authorized ? null : context.RemoteEndPoint.Address))
        {
            await RespondError(
                context,
                ErrorCode.BadRequest,
                HttpStatusCode.TooManyRequests,
                "Too many requests");
            return false;
        }

        if (authorized)
            return true;

        await RespondError(
            context,
            ErrorCode.AuthenticationInvalid,
            HttpStatusCode.Unauthorized,
            "Authorization is invalid");
        _sawmill.Info($"Unauthorized access attempt to round state API from {context.RemoteEndPoint}");
        return false;
    }

    private bool RoundStateTryCountRequest(IPAddress? failedFrom)
    {
        var limit = _config.GetCVar(NCCVars.AdminAssistRoundStateRateLimit);

        lock (_roundStateLock)
        {
            if (Stopwatch.GetElapsedTime(_roundStateWindowStart) > RoundStateRateLimitPeriod)
            {
                _roundStateFailures.Clear();
                _roundStateAccepted = 0;
                _roundStateWindowStart = Stopwatch.GetTimestamp();
            }

            if (failedFrom == null)
                return ++_roundStateAccepted <= limit;

            if (!_roundStateFailures.TryGetValue(failedFrom, out var count) &&
                _roundStateFailures.Count >= RoundStateMaxTrackedAddresses)
            {
                return false;
            }

            if (count >= limit)
                return false;

            _roundStateFailures[failedFrom] = count + 1;
            return true;
        }
    }

    private static bool RoundStateTokenMatches(IStatusHandlerContext context, string token)
    {
        if (!context.RequestHeaders.TryGetValue("Authorization", out var header))
            return false;

        var value = header.ToString();
        var prefix = SS14TokenScheme + " ";
        if (!value.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(value[prefix.Length..].Trim())),
            SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    private Task<RoundStateResponse> GetRoundState()
    {
        lock (_roundStateLock)
        {
            if (_roundStateCache != null && Stopwatch.GetElapsedTime(_roundStateCachedAt) < RoundStateCacheTime)
                return Task.FromResult(_roundStateCache);

            if (_roundStateInFlight is not { IsCompleted: false })
                _roundStateInFlight = RefreshRoundState();

            return _roundStateInFlight;
        }
    }

    private async Task<RoundStateResponse> RefreshRoundState()
    {
        var state = await RunOnMainThread(BuildRoundState);

        lock (_roundStateLock)
        {
            _roundStateCache = state;
            _roundStateCachedAt = Stopwatch.GetTimestamp();
        }

        return state;
    }

    private RoundStateResponse BuildRoundState()
    {
        var ticker = _entitySystemManager.GetEntitySystem<ServerGameTicker>();
        var facts = _entitySystemManager.GetEntitySystem<AdminAssistFactsSystem>();

        var players = new List<RoundStateResponse.Player>();
        foreach (var session in _playerManager.Sessions)
        {
            var player = facts.GetFacts(session, withBeacon: false);
            players.Add(new RoundStateResponse.Player
            {
                UserId = session.UserId.UserId,
                Username = session.Name,
                CharacterName = player.Character,
                JobId = player.JobId,
                JobName = player.Job,
                AntagRoles = player.Antags
                    .Select(a => new RoundStateResponse.Role { Id = a.Id, Name = a.Name })
                    .ToList(),
                State = player.State,
                IsAdmin = _adminManager.GetAdminData(session) is { Stealth: false } admin && admin.HasFlag(AdminFlags.Adminhelp),
                Objectives = player.Objectives,
                Briefing = player.Briefing,
            });
        }

        var map = _gameMapManager.GetSelectedMap();
        return new RoundStateResponse
        {
            ServerName = _config.GetCVar(CCVars.AdminLogsServerName),
            RoundId = ticker.RoundDatabaseId,
            RoundNumber = ticker.RoundId,
            RunLevel = ticker.RunLevel.ToString(),
            RoundDurationSeconds = (int) ticker.RoundDuration().TotalSeconds,
            GamePreset = ticker.CurrentPreset?.ID,
            MapId = map?.ID,
            MapName = map?.MapName,
            PlayerCount = players.Count,
            Players = players,
            Motd = _config.GetCVar(CCVars.MOTD),
        };
    }

    private sealed class RoundStateResponse
    {
        public required string ServerName { get; init; }

        public required int RoundId { get; init; }

        public required int RoundNumber { get; init; }

        public required string RunLevel { get; init; }
        public required int RoundDurationSeconds { get; init; }
        public required string? GamePreset { get; init; }
        public required string? MapId { get; init; }
        public required string? MapName { get; init; }
        public required int PlayerCount { get; init; }
        public required List<Player> Players { get; init; }
        public required string Motd { get; init; }

        public sealed class Player
        {
            public required Guid UserId { get; init; }
            public required string Username { get; init; }
            public required string? CharacterName { get; init; }
            public required string? JobId { get; init; }
            public required string? JobName { get; init; }
            public required List<Role> AntagRoles { get; init; }
            public required string State { get; init; }
            public required bool IsAdmin { get; init; }
            public required List<string> Objectives { get; init; }
            public required string? Briefing { get; init; }
        }

        public sealed class Role
        {
            public required string Id { get; init; }
            public required string Name { get; init; }
        }
    }
}
