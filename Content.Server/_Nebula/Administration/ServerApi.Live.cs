// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using System.Web;
using Content.Server._Nebula.Administration.Systems;
using Robust.Server.ServerStatus;

namespace Content.Server.Administration;

public sealed partial class ServerApi
{
    private const string LivePath = "/admin_assist/live/";

    private void InitializeLive()
    {
        _statusHost.AddHandler(async context =>
        {
            if (context.RequestMethod != HttpMethod.Get
                || !context.Url.AbsolutePath.StartsWith(LivePath, StringComparison.Ordinal))
                return false;

            if (!await CheckRoundStateAccess(context))
                return RoundStateEnabled();

            object? answer;
            try
            {
                answer = await RunOnMainThread(() => BuildLive(context.Url)).WaitAsync(RoundStateMainThreadTimeout);
            }
            catch (TimeoutException)
            {
                await RespondError(context, ErrorCode.BadRequest, HttpStatusCode.ServiceUnavailable, "Server is busy");
                return true;
            }

            if (answer == null)
            {
                await RespondError(context, ErrorCode.BadRequest, HttpStatusCode.NotFound, "Not found");
                return true;
            }

            await context.RespondJsonAsync(answer);
            return true;
        });
    }

    private object? BuildLive(Uri url)
    {
        var facts = _entitySystemManager.GetEntitySystem<AdminAssistFactsSystem>();
        var query = HttpUtility.ParseQueryString(url.Query);
        var hasUser = Guid.TryParse(query["user"], out var user);

        switch (url.AbsolutePath[LivePath.Length..])
        {
            case "inventory" when hasUser:
                return facts.GetInventory(user);
            case "health" when hasUser:
                return facts.GetHealth(user);
            case "nearby" when hasUser:
                return float.TryParse(query["radius"], NumberStyles.Float, CultureInfo.InvariantCulture, out var radius)
                       && float.IsFinite(radius)
                    ? facts.GetNearby(user, radius)
                    : null;
            case "entity":
                return int.TryParse(query["entity"], NumberStyles.None, CultureInfo.InvariantCulture, out var entity)
                    ? facts.Inspect(entity)
                    : null;
            default:
                return null;
        }
    }
}
