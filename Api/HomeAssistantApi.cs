using PuckDrop.Models.Api;
using PuckDrop.Models.Domain;
using PuckDrop.Services;

namespace PuckDrop.Api;

/// <summary>
/// A small JSON API for Home Assistant: what is on, and switching webhooks on and off.
/// Every "team" parameter is optional and defaults to the favorite team.
/// </summary>
public static class HomeAssistantApi
{
    /// <summary>
    /// A game as seen by one team.
    /// </summary>
    public record GameInfo(
        int Id, string State, DateTime StartTimeUtc, bool IsHome, string Opponent, string OpponentName,
        string Summary, string? Venue, int? Score, int? OpponentScore);

    /// <summary>
    /// Whether a team's webhooks will fire. Mode is "on", "paused" or "paused_for_game".
    /// </summary>
    public record WebhookState(bool Active, string Mode, int EnabledRules, int TotalRules);

    /// <summary>
    /// Everything a dashboard needs in one call. Game is the live game, or else the next one.
    /// </summary>
    public record StatusInfo(string Team, string TeamName, GameInfo? Game, WebhookState Webhooks);

    /// <summary>
    /// A webhook rule, without its target URL (Home Assistant webhook IDs are secrets).
    /// </summary>
    public record RuleInfo(int Id, string? Name, string Team, string EventType, bool Enabled, int DelaySeconds);

    /// <summary>
    /// Maps the API endpoints.
    /// </summary>
    /// <param name="app">The endpoint route builder.</param>
    public static void MapHomeAssistantApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/status", (string? team, ITeamService teams, INhlApiClient nhl, IWebhookRuleService rules, CancellationToken ct) =>
            ForTeamAsync(team, teams, ct, async t => Results.Ok(await GetStatusAsync(t, nhl, rules, ct))));

        api.MapGet("/schedule", (string? team, int? count, ITeamService teams, INhlApiClient nhl, CancellationToken ct) =>
            ForTeamAsync(team, teams, ct, async t =>
            {
                var games = await GetUpcomingAsync(t, nhl, ct);
                return games == null
                    ? NhlUnavailable()
                    : Results.Ok(new { team = t, games = games.Take(Math.Clamp(count ?? 5, 1, 82)) });
            }));

        api.MapGet("/webhooks", async (IWebhookRuleService rules, CancellationToken ct) =>
            (await rules.GetAllRulesAsync(ct)).Select(ToRuleInfo));

        api.MapPost("/webhooks/{id:int}/enable", (int id, IWebhookRuleService rules, CancellationToken ct) =>
            SetEnabledAsync(id, true, rules, ct));

        api.MapPost("/webhooks/{id:int}/disable", (int id, IWebhookRuleService rules, CancellationToken ct) =>
            SetEnabledAsync(id, false, rules, ct));

        // Off until resumed
        api.MapPost("/webhooks/pause", (string? team, ITeamService teams, INhlApiClient nhl, IWebhookRuleService rules, CancellationToken ct) =>
            ForTeamAsync(team, teams, ct, async t =>
            {
                await rules.PauseAsync(t, null, ct);
                return Results.Ok(await GetStatusAsync(t, nhl, rules, ct));
            }));

        // Off for the live game, or else the next one; later games are unaffected
        api.MapPost("/webhooks/pause-game", (string? team, ITeamService teams, INhlApiClient nhl, IWebhookRuleService rules, CancellationToken ct) =>
            ForTeamAsync(team, teams, ct, async t =>
            {
                var game = (await GetUpcomingAsync(t, nhl, ct))?.FirstOrDefault();
                if (game == null)
                {
                    return NhlUnavailable("No live or upcoming game was found, so nothing was paused.");
                }

                await rules.PauseAsync(t, game.Id, ct);
                return Results.Ok(await GetStatusAsync(t, nhl, rules, ct));
            }));

        api.MapPost("/webhooks/resume", (string? team, ITeamService teams, INhlApiClient nhl, IWebhookRuleService rules, CancellationToken ct) =>
            ForTeamAsync(team, teams, ct, async t =>
            {
                await rules.ResumeAsync(t, ct);
                return Results.Ok(await GetStatusAsync(t, nhl, rules, ct));
            }));
    }

    private static IResult NhlUnavailable(string message = "The NHL schedule is not available right now.") =>
        Results.Json(new { error = message }, statusCode: StatusCodes.Status503ServiceUnavailable);

    private static RuleInfo ToRuleInfo(WebhookRule rule) =>
        new(rule.Id, rule.Name, rule.TeamAbbrev, rule.EventType.ToString(), rule.IsEnabled, rule.DelaySeconds);

    /// <summary>
    /// Runs a request for the given team, or the favorite team when none is given.
    /// </summary>
    private static async Task<IResult> ForTeamAsync(
        string? team, ITeamService teams, CancellationToken cancellationToken, Func<string, Task<IResult>> handler)
    {
        team = string.IsNullOrWhiteSpace(team)
            ? (await teams.GetFavoriteTeamAsync(cancellationToken))?.TeamAbbrev
            : team.Trim().ToUpperInvariant();

        if (team == null)
        {
            return Results.BadRequest(new { error = "No favorite team is set. Pick one in Puck Drop or add ?team=STL." });
        }

        return TeamLogoHelper.TeamNames.ContainsKey(team)
            ? await handler(team)
            : Results.NotFound(new { error = $"Unknown team '{team}'." });
    }

    private static async Task<IResult> SetEnabledAsync(
        int id, bool enabled, IWebhookRuleService rules, CancellationToken cancellationToken)
    {
        var rule = await rules.GetRuleByIdAsync(id, cancellationToken);
        if (rule == null)
        {
            return Results.NotFound(new { error = $"Webhook {id} does not exist." });
        }

        rule.IsEnabled = enabled;
        return Results.Ok(ToRuleInfo(await rules.UpdateRuleAsync(rule, cancellationToken)));
    }

    private static async Task<StatusInfo> GetStatusAsync(
        string team, INhlApiClient nhl, IWebhookRuleService rules, CancellationToken cancellationToken)
    {
        var game = (await GetUpcomingAsync(team, nhl, cancellationToken))?.FirstOrDefault();
        var teamRules = (await rules.GetAllRulesAsync(cancellationToken)).Where(r => r.TeamAbbrev == team).ToList();
        var pause = await rules.GetPauseAsync(team, cancellationToken);

        var mode = pause switch
        {
            null => "on",
            { GameId: null } => "paused",
            // If the NHL is unreachable we cannot tell that the paused game is over, so report the pause
            _ when game == null || pause.GameId == game.Id => "paused_for_game",
            _ => "on"
        };
        var enabled = teamRules.Count(r => r.IsEnabled);

        return new StatusInfo(
            team, TeamLogoHelper.GetTeamName(team), game,
            new WebhookState(mode == "on" && enabled > 0, mode, enabled, teamRules.Count));
    }

    /// <summary>
    /// Gets the team's live game, if any, followed by its upcoming games.
    /// </summary>
    /// <returns>The games in order, or null when the NHL API could not be reached.</returns>
    private static async Task<List<GameInfo>?> GetUpcomingAsync(
        string team, INhlApiClient nhl, CancellationToken cancellationToken)
    {
        var scoreboardTask = nhl.GetScoreboardAsync(cancellationToken);
        var scheduleTask = nhl.GetSeasonScheduleAsync(team, nhl.GetCurrentSeason(), cancellationToken);
        await Task.WhenAll(scoreboardTask, scheduleTask);
        if (scheduleTask.Result == null)
        {
            return null;
        }

        // The schedule is cached for hours, so today's scoreboard has the final say on a game's state
        var today = (scoreboardTask.Result?.Games ?? []).ToDictionary(g => g.Id);

        return scheduleTask.Result.Games
            .Where(g => g.GameScheduleState is "OK" or "")
            .Select(g => ToGameInfo(g, today.GetValueOrDefault(g.Id), team))
            .Where(g => g.State == "live"
                || (g.State == "upcoming" && (today.ContainsKey(g.Id) || g.StartTimeUtc > DateTime.UtcNow)))
            .OrderBy(g => g.StartTimeUtc)
            .ToList();
    }

    private static GameInfo ToGameInfo(ScheduleGame game, ScoreboardGame? today, string team)
    {
        var isHome = game.HomeTeam.Abbrev == team;
        var opponent = isHome ? game.AwayTeam.Abbrev : game.HomeTeam.Abbrev;
        var state = (today?.GameState ?? game.GameState) switch
        {
            "LIVE" or "CRIT" => "live",
            "FUT" or "PRE" => "upcoming",
            _ => "finished"
        };
        var isLive = state == "live";

        return new GameInfo(
            game.Id, state, game.StartTimeUtc, isHome, opponent, TeamLogoHelper.GetTeamName(opponent),
            $"{game.AwayTeam.Abbrev} @ {game.HomeTeam.Abbrev}", game.Venue.Default,
            isLive ? (isHome ? today?.HomeTeam : today?.AwayTeam)?.Score : null,
            isLive ? (isHome ? today?.AwayTeam : today?.HomeTeam)?.Score : null);
    }
}
