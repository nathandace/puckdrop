using System.ComponentModel;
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
    private const string TeamHelp = "Team abbreviation, e.g. STL. Defaults to the favorite team.";

    /// <summary>
    /// A game as seen by one team.
    /// </summary>
    [Description("A game as seen by one team.")]
    public record GameInfo(
        int Id,
        [property: Description("\"live\" or \"upcoming\".")] string State,
        DateTime StartTimeUtc,
        bool IsHome,
        string Opponent,
        string OpponentName,
        [property: Description("Away @ home, e.g. \"STL @ VGK\".")] string Summary,
        string? Venue,
        [property: Description("The team's own score. Null unless the game is live.")] int? Score,
        [property: Description("Null unless the game is live.")] int? OpponentScore);

    /// <summary>
    /// Whether a team's webhooks will fire. Mode is "on", "paused" or "paused_for_game".
    /// </summary>
    [Description("Whether a team's webhooks will fire.")]
    public record WebhookState(
        [property: Description("True when webhooks are not paused and at least one rule is enabled.")] bool Active,
        [property: Description("\"on\", \"paused\" (until resumed) or \"paused_for_game\" (ends by itself after the game).")] string Mode,
        int EnabledRules,
        int TotalRules);

    /// <summary>
    /// Everything a dashboard needs in one call. Game is the live game, or else the next one.
    /// </summary>
    public record StatusInfo(
        string Team,
        string TeamName,
        [property: Description("The live game, or else the next one. Null when there is none or the NHL is unreachable.")] GameInfo? Game,
        WebhookState Webhooks);

    /// <summary>
    /// A team's live and upcoming games.
    /// </summary>
    public record ScheduleInfo(string Team, IEnumerable<GameInfo> Games);

    /// <summary>
    /// Why a request failed.
    /// </summary>
    public record ErrorInfo(string Error);

    /// <summary>
    /// A webhook rule, without its target URL (Home Assistant webhook IDs are secrets).
    /// </summary>
    [Description("A webhook rule. The target URL is left out because Home Assistant webhook IDs are secrets.")]
    public record RuleInfo(
        int Id,
        string? Name,
        string Team,
        [property: Description("The event that triggers it, e.g. GoalScored or PowerPlayStart.")] string EventType,
        [property: Description("The rule's own setting. A pause does not change it.")] bool Enabled,
        int DelaySeconds);

    /// <summary>
    /// Maps the API endpoints.
    /// </summary>
    /// <param name="app">The endpoint route builder.</param>
    public static void MapHomeAssistantApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");
        var games = api.MapGroup("").WithTags("Games");
        var webhooks = api.MapGroup("").WithTags("Webhooks");

        games.MapGet("/status", ([Description(TeamHelp)] string? team, ITeamService teams, INhlApiClient nhl, IWebhookRuleService rules, CancellationToken ct) =>
            ForTeamAsync(team, teams, ct, async t => Results.Ok(await GetStatusAsync(t, nhl, rules, ct))))
            .WithSummary("Live or next game, and whether webhooks are on")
            .ForTeam<StatusInfo>();

        games.MapGet("/schedule", ([Description(TeamHelp)] string? team, [Description("How many games to return, 1 to 82. Defaults to 5.")] int? count, ITeamService teams, INhlApiClient nhl, CancellationToken ct) =>
            ForTeamAsync(team, teams, ct, async t =>
            {
                var upcoming = await GetUpcomingAsync(t, nhl, ct);
                return upcoming == null
                    ? NhlUnavailable()
                    : Results.Ok(new ScheduleInfo(t, upcoming.Take(Math.Clamp(count ?? 5, 1, 82))));
            }))
            .WithSummary("Live game (if any) and upcoming games")
            .ForTeam<ScheduleInfo>()
            .Produces<ErrorInfo>(StatusCodes.Status503ServiceUnavailable);

        webhooks.MapGet("/webhooks", async (IWebhookRuleService rules, CancellationToken ct) =>
            (await rules.GetAllRulesAsync(ct)).Select(ToRuleInfo))
            .WithSummary("All webhook rules and whether each is enabled");

        webhooks.MapPost("/webhooks/{id:int}/enable", (int id, IWebhookRuleService rules, CancellationToken ct) =>
            SetEnabledAsync(id, true, rules, ct))
            .WithSummary("Turn one webhook on")
            .Produces<RuleInfo>()
            .Produces<ErrorInfo>(StatusCodes.Status404NotFound);

        webhooks.MapPost("/webhooks/{id:int}/disable", (int id, IWebhookRuleService rules, CancellationToken ct) =>
            SetEnabledAsync(id, false, rules, ct))
            .WithSummary("Turn one webhook off")
            .Produces<RuleInfo>()
            .Produces<ErrorInfo>(StatusCodes.Status404NotFound);

        webhooks.MapPost("/webhooks/{id:int}/delay", async (
            int id,
            [Description("Seconds to add, e.g. 1 to fire later or -1 to fire sooner.")] int? change,
            [Description("The exact delay to set, instead of a change.")] int? seconds,
            IWebhookRuleService rules, CancellationToken ct) =>
        {
            if (change.HasValue == seconds.HasValue)
            {
                return Results.BadRequest(new ErrorInfo("Add either ?change=1 (or -1) or ?seconds=25."));
            }

            return RuleResult(id, change.HasValue
                ? await rules.ChangeDelayAsync(id, change.Value, ct)
                : await rules.SetDelayAsync(id, seconds!.Value, ct));
        })
            .WithSummary("Make one webhook fire later or sooner")
            .WithDescription("Give either change or seconds. The delay always stays between 0 and 120 seconds. "
                + "It applies from the next event; one that is already waiting keeps its old delay.")
            .Produces<RuleInfo>()
            .Produces<ErrorInfo>(StatusCodes.Status400BadRequest)
            .Produces<ErrorInfo>(StatusCodes.Status404NotFound);

        webhooks.MapPost("/webhooks/pause", ([Description(TeamHelp)] string? team, ITeamService teams, INhlApiClient nhl, IWebhookRuleService rules, CancellationToken ct) =>
            ForTeamAsync(team, teams, ct, async t =>
            {
                await rules.PauseAsync(t, null, ct);
                return Results.Ok(await GetStatusAsync(t, nhl, rules, ct));
            }))
            .WithSummary("Silence a team's webhooks until resumed")
            .WithDescription("Each rule keeps its own on/off setting. Events missed while paused are not sent later.")
            .ForTeam<StatusInfo>();

        webhooks.MapPost("/webhooks/pause-game", ([Description(TeamHelp)] string? team, ITeamService teams, INhlApiClient nhl, IWebhookRuleService rules, CancellationToken ct) =>
            ForTeamAsync(team, teams, ct, async t =>
            {
                var game = (await GetUpcomingAsync(t, nhl, ct))?.FirstOrDefault();
                if (game == null)
                {
                    return NhlUnavailable("No live or upcoming game was found, so nothing was paused.");
                }

                await rules.PauseAsync(t, game.Id, ct);
                return Results.Ok(await GetStatusAsync(t, nhl, rules, ct));
            }))
            .WithSummary("Silence a team's webhooks for one game")
            .WithDescription("Applies to the live game, or else the next one, and ends by itself. "
                + "Returns 503 and pauses nothing if no game can be found.")
            .ForTeam<StatusInfo>()
            .Produces<ErrorInfo>(StatusCodes.Status503ServiceUnavailable);

        webhooks.MapPost("/webhooks/resume", ([Description(TeamHelp)] string? team, ITeamService teams, INhlApiClient nhl, IWebhookRuleService rules, CancellationToken ct) =>
            ForTeamAsync(team, teams, ct, async t =>
            {
                await rules.ResumeAsync(t, ct);
                return Results.Ok(await GetStatusAsync(t, nhl, rules, ct));
            }))
            .WithSummary("End either kind of pause")
            .ForTeam<StatusInfo>();
    }

    /// <summary>
    /// Documents the responses shared by every endpoint that takes a team.
    /// </summary>
    private static RouteHandlerBuilder ForTeam<T>(this RouteHandlerBuilder endpoint) => endpoint
        .Produces<T>()
        .Produces<ErrorInfo>(StatusCodes.Status400BadRequest)
        .Produces<ErrorInfo>(StatusCodes.Status404NotFound);

    private static IResult NhlUnavailable(string message = "The NHL schedule is not available right now.") =>
        Results.Json(new ErrorInfo(message), statusCode: StatusCodes.Status503ServiceUnavailable);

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
            return Results.BadRequest(new ErrorInfo("No favorite team is set. Pick one in Puck Drop or add ?team=STL."));
        }

        return TeamLogoHelper.TeamNames.ContainsKey(team)
            ? await handler(team)
            : Results.NotFound(new ErrorInfo($"Unknown team '{team}'."));
    }

    private static async Task<IResult> SetEnabledAsync(
        int id, bool enabled, IWebhookRuleService rules, CancellationToken cancellationToken) =>
        RuleResult(id, await rules.SetEnabledAsync(id, enabled, cancellationToken));

    /// <summary>
    /// Returns a rule, or an error if there was none with that ID.
    /// </summary>
    private static IResult RuleResult(int id, WebhookRule? rule) => rule == null
        ? Results.NotFound(new ErrorInfo($"Webhook {id} does not exist."))
        : Results.Ok(ToRuleInfo(rule));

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
