using Microsoft.EntityFrameworkCore;
using PuckDrop.Data;
using PuckDrop.Helpers;
using PuckDrop.Models.Api;
using PuckDrop.Models.Domain;
using PuckDrop.Models.Webhooks;

namespace PuckDrop.Services;

/// <summary>
/// Service for processing game events and triggering webhooks.
/// </summary>
public class EventProcessingService : IEventProcessingService
{
    private readonly IDbContextFactory<NhlDbContext> _dbContextFactory;
    private readonly IWebhookRuleService _webhookRuleService;
    private readonly IWebhookDispatchService _webhookDispatchService;
    private readonly ILogger<EventProcessingService> _logger;

    /// <summary>
    /// Event type codes from NHL API.
    /// </summary>
    private static class EventTypeCodes
    {
        public const int Goal = 505;
        public const int Penalty = 509;
        public const int PeriodStart = 520;
        public const int PeriodEnd = 521;
        public const int GameEnd = 524;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="EventProcessingService"/> class.
    /// </summary>
    /// <param name="dbContextFactory">The database context factory.</param>
    /// <param name="webhookRuleService">The webhook rule service.</param>
    /// <param name="webhookDispatchService">The webhook dispatch service.</param>
    /// <param name="logger">The logger.</param>
    public EventProcessingService(
        IDbContextFactory<NhlDbContext> dbContextFactory,
        IWebhookRuleService webhookRuleService,
        IWebhookDispatchService webhookDispatchService,
        ILogger<EventProcessingService> logger)
    {
        _dbContextFactory = dbContextFactory;
        _webhookRuleService = webhookRuleService;
        _webhookDispatchService = webhookDispatchService;
        _logger = logger;
    }

    /// <summary>
    /// Start of the ID that records a sent pre-game reminder.
    /// </summary>
    private const string StartingSoonPrefix = "starting_soon_";

    /// <summary>
    /// Something that happened in a game and may trigger webhooks.
    /// </summary>
    /// <param name="Id">Identifier that is stable across polls, used to fire each event once.</param>
    /// <param name="Type">The event type.</param>
    /// <param name="Teams">The teams whose rules should fire.</param>
    /// <param name="CreatePayload">Builds the payload for one of those teams.</param>
    private record GameEvent(
        string Id, WebhookEventType Type, string[] Teams, Func<string, WebhookPayload> CreatePayload);

    /// <inheritdoc />
    public async Task<int> ProcessGameEventsAsync(
        int gameId,
        PlayByPlayResponse playByPlay,
        GameLandingResponse landing,
        CancellationToken cancellationToken = default)
    {
        if (playByPlay?.Plays == null || landing == null)
        {
            return 0;
        }

        var isFinished = landing.GameState is "OVER" or "FINAL" or "OFF";
        if (isFinished && landing.StartTimeUtc < DateTime.UtcNow.AddDays(-1))
        {
            // Someone is looking at an old game. Its processed events may already be cleaned up,
            // so handling it here would fire every webhook again.
            return 0;
        }

        // Pre-fetch all processed events for this game in a single query
        var processedIds = await GetProcessedEventIdsAsync(gameId, cancellationToken);
        var newEvents = GetGameEvents(playByPlay, landing)
            .Where(e => !processedIds.Contains(e.Id))
            .ToList();

        if (newEvents.Count == 0)
        {
            return 0;
        }

        // First sight of a game that is already well underway: take what has happened as read
        // rather than firing it all at once.
        if (!processedIds.Any(id => !id.StartsWith(StartingSoonPrefix)) && (isFinished || landing.PeriodDescriptor?.Number > 1))
        {
            _logger.LogInformation(
                "Game {GameId} was first seen in progress - skipping {Count} earlier events", gameId, newEvents.Count);
            await BatchMarkEventsProcessedAsync(
                gameId, newEvents.Select(e => (e.Id, e.Type)).DistinctBy(e => e.Id).ToList(), cancellationToken);
            return 0;
        }

        // Pre-fetch all enabled rules for both teams (single query per team)
        var rulesByTeam = new Dictionary<string, Dictionary<WebhookEventType, List<WebhookRule>>>();
        foreach (var team in new[] { landing.HomeTeam.Abbrev, landing.AwayTeam.Abbrev })
        {
            rulesByTeam[team] = await _webhookRuleService.GetAllEnabledRulesForTeamAsync(team, cancellationToken);
        }

        await BatchMarkEventsProcessedAsync(
            gameId, newEvents.Select(e => (e.Id, e.Type)).DistinctBy(e => e.Id).ToList(), cancellationToken);

        foreach (var gameEvent in newEvents)
        {
            foreach (var team in gameEvent.Teams)
            {
                if (!rulesByTeam.TryGetValue(team, out var teamRules)
                    || !teamRules.TryGetValue(gameEvent.Type, out var rules))
                {
                    continue;
                }

                var payload = gameEvent.CreatePayload(team);
                foreach (var rule in rules)
                {
                    // Not awaited: a rule's delay or retries must not hold up other webhooks or the next poll
                    _ = SendAsync(rule, payload, gameEvent.Type, gameId, cancellationToken);
                }
            }
        }

        return newEvents.Count;
    }

    /// <inheritdoc />
    public async Task ProcessGameStartingSoonAsync(
        int gameId, string team, string homeTeam, string awayTeam, CancellationToken cancellationToken = default)
    {
        var rules = await _webhookRuleService.GetEnabledRulesForEventAsync(
            WebhookEventType.GameStartingSoon, team, cancellationToken);
        var eventId = StartingSoonPrefix + team;

        if (rules.Count == 0 || (await GetProcessedEventIdsAsync(gameId, cancellationToken)).Contains(eventId))
        {
            return;
        }

        await BatchMarkEventsProcessedAsync(gameId, [(eventId, WebhookEventType.GameStartingSoon)], cancellationToken);

        var payload = new WebhookPayload
        {
            EventType = WebhookEventType.GameStartingSoon.ToString(),
            Timestamp = DateTime.UtcNow,
            GameId = gameId,
            Period = 1,
            TimeInPeriod = "20:00",
            HomeTeam = homeTeam,
            AwayTeam = awayTeam,
            Details = new WebhookEventDetails { Team = team }
        };

        foreach (var rule in rules)
        {
            _ = SendAsync(rule, payload, WebhookEventType.GameStartingSoon, gameId, cancellationToken);
        }
    }

    /// <summary>
    /// Sends one webhook, so that a failure does not stop the others.
    /// </summary>
    private async Task SendAsync(
        WebhookRule rule, WebhookPayload payload, WebhookEventType eventType, int gameId, CancellationToken cancellationToken)
    {
        try
        {
            if (await _webhookDispatchService.SendWebhookAsync(rule, payload, cancellationToken))
            {
                _logger.LogInformation(
                    "Webhook sent for {EventType} in game {GameId} to {RuleName}",
                    eventType, gameId, rule.Name ?? $"{rule.TeamAbbrev} webhook");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The app is shutting down
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send webhook for {EventType} in game {GameId}", eventType, gameId);
        }
    }

    /// <summary>
    /// Lists everything that has happened in the game so far that a webhook can be triggered by.
    /// </summary>
    private static IEnumerable<GameEvent> GetGameEvents(PlayByPlayResponse playByPlay, GameLandingResponse landing)
    {
        var home = landing.HomeTeam.Abbrev;
        var away = landing.AwayTeam.Abbrev;
        string[] bothTeams = [home, away];

        var changesByPlay = StrengthTracker.GetChanges(playByPlay.Plays).ToLookup(c => c.Play);

        foreach (var play in playByPlay.Plays)
        {
            if (MapPlayToEventType(play) is { } eventType)
            {
                // Goals and penalties belong to one team; period and game events go to both
                var owner = eventType is WebhookEventType.GoalScored or WebhookEventType.PenaltyCommitted
                    ? GetTeamAbbrevFromId(play.Details?.EventOwnerTeamId, playByPlay)
                    : null;

                yield return new GameEvent(
                    $"{play.EventId}_{play.TypeCode}",
                    eventType,
                    owner != null ? [owner] : bothTeams,
                    _ => CreatePayload(eventType, play, playByPlay, landing));
            }

            foreach (var change in changesByPlay[play])
            {
                yield return new GameEvent(
                    $"{change.Type}_{(change.IsHome ? home : away)}_{change.Ordinal}",
                    change.Type,
                    [change.IsHome ? home : away],
                    team =>
                    {
                        var payload = CreateTeamPayload(change.Type, landing, team);
                        payload.Period = change.Play.PeriodDescriptor.Number;
                        payload.TimeInPeriod = change.Play.TimeInPeriod;
                        payload.Details!.Strength = change.Strength;
                        return payload;
                    });
            }
        }

        if (landing.GameState is "LIVE" or "CRIT")
        {
            if (landing.PeriodDescriptor?.PeriodType == "OT")
            {
                yield return new GameEvent(
                    $"ot_start_{landing.PeriodDescriptor.Number}", WebhookEventType.OvertimeStart, bothTeams,
                    team => CreateTeamPayload(WebhookEventType.OvertimeStart, landing, team));
            }
            else if (landing.PeriodDescriptor?.PeriodType == "SO")
            {
                yield return new GameEvent(
                    "so_start", WebhookEventType.ShootoutStart, bothTeams,
                    team => CreateTeamPayload(WebhookEventType.ShootoutStart, landing, team));
            }
        }
        else if (landing.GameState is "FINAL" or "OFF")
        {
            var homeWon = landing.HomeTeam.Score > landing.AwayTeam.Score;
            yield return new GameEvent(
                "game_result", WebhookEventType.TeamWin, [homeWon ? home : away],
                team => CreateTeamPayload(WebhookEventType.TeamWin, landing, team));
            yield return new GameEvent(
                "game_result", WebhookEventType.TeamLoss, [homeWon ? away : home],
                team => CreateTeamPayload(WebhookEventType.TeamLoss, landing, team));
        }
    }

    /// <summary>
    /// Creates a payload that only names the team it is about.
    /// </summary>
    private static WebhookPayload CreateTeamPayload(WebhookEventType eventType, GameLandingResponse landing, string team)
    {
        var payload = CreateBasePayload(eventType, landing);
        payload.Details = new WebhookEventDetails { Team = team };
        return payload;
    }

    /// <summary>
    /// Gets all processed event IDs for a game in a single query.
    /// </summary>
    private async Task<HashSet<string>> GetProcessedEventIdsAsync(int gameId, CancellationToken cancellationToken)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var eventIds = await context.ProcessedEvents
            .Where(e => e.GameId == gameId)
            .Select(e => e.EventId)
            .ToListAsync(cancellationToken);
        return new HashSet<string>(eventIds);
    }

    /// <summary>
    /// Batch marks multiple events as processed in a single transaction.
    /// </summary>
    private async Task BatchMarkEventsProcessedAsync(
        int gameId,
        List<(string EventId, WebhookEventType EventType)> events,
        CancellationToken cancellationToken)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        // Get existing event IDs to avoid duplicates
        var eventIds = events.Select(e => e.EventId).ToList();
        var existingEventIds = await context.ProcessedEvents
            .Where(e => e.GameId == gameId && eventIds.Contains(e.EventId))
            .Select(e => e.EventId)
            .ToListAsync(cancellationToken);
        var existingSet = new HashSet<string>(existingEventIds);

        // Add only new events
        var newEvents = events
            .Where(e => !existingSet.Contains(e.EventId))
            .Select(e => new ProcessedEvent
            {
                GameId = gameId,
                EventId = e.EventId,
                EventType = e.EventType,
                ProcessedAt = DateTime.UtcNow
            });

        context.ProcessedEvents.AddRange(newEvents);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogDebug(ex, "Some events for game {GameId} already processed (race condition)", gameId);
        }
    }

    /// <inheritdoc />
    public async Task<int> CleanupOldEventsAsync(DateTime olderThan, CancellationToken cancellationToken = default)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        // Use ExecuteDeleteAsync for better performance - deletes directly in database
        // without loading entities into memory
        var deletedCount = await context.ProcessedEvents
            .Where(e => e.ProcessedAt < olderThan)
            .ExecuteDeleteAsync(cancellationToken);

        if (deletedCount > 0)
        {
            _logger.LogInformation("Cleaned up {Count} old processed events", deletedCount);
        }

        return deletedCount;
    }

    /// <summary>
    /// Maps a play to a webhook event type.
    /// </summary>
    /// <param name="play">The play.</param>
    /// <returns>The webhook event type or null if not mapped.</returns>
    private static WebhookEventType? MapPlayToEventType(Play play)
    {
        return play.TypeCode switch
        {
            EventTypeCodes.Goal => WebhookEventType.GoalScored,
            EventTypeCodes.Penalty => WebhookEventType.PenaltyCommitted,
            EventTypeCodes.PeriodStart => play.PeriodDescriptor?.Number == 1
                ? WebhookEventType.GameStart
                : WebhookEventType.PeriodStart,
            EventTypeCodes.PeriodEnd => WebhookEventType.PeriodEnd,
            EventTypeCodes.GameEnd => WebhookEventType.GameEnd,
            _ => null
        };
    }

    /// <summary>
    /// Creates a webhook payload from a play.
    /// </summary>
    private static WebhookPayload CreatePayload(
        WebhookEventType eventType,
        Play play,
        PlayByPlayResponse playByPlay,
        GameLandingResponse landing)
    {
        var payload = CreateBasePayload(eventType, landing);
        payload.Period = play.PeriodDescriptor.Number;
        payload.TimeInPeriod = play.TimeInPeriod;

        if (play.Details != null)
        {
            payload.Details = new WebhookEventDetails
            {
                Team = GetTeamAbbrevFromId(play.Details.EventOwnerTeamId, playByPlay)
            };

            if (eventType == WebhookEventType.GoalScored)
            {
                payload.Details.Player = GetPlayerName(play.Details.ScoringPlayerId, playByPlay);
                payload.Details.JerseyNumber = GetJerseyNumber(play.Details.ScoringPlayerId, playByPlay);
                if (play.Details.Assist1PlayerId.HasValue)
                {
                    payload.Details.Assists = new List<string>();
                    var assist1 = GetPlayerName(play.Details.Assist1PlayerId, playByPlay);
                    if (!string.IsNullOrEmpty(assist1))
                    {
                        payload.Details.Assists.Add(assist1);
                    }

                    if (play.Details.Assist2PlayerId.HasValue)
                    {
                        var assist2 = GetPlayerName(play.Details.Assist2PlayerId, playByPlay);
                        if (!string.IsNullOrEmpty(assist2))
                        {
                            payload.Details.Assists.Add(assist2);
                        }
                    }
                }

                if (play.Details.HomeScore.HasValue)
                {
                    payload.HomeScore = play.Details.HomeScore.Value;
                }

                if (play.Details.AwayScore.HasValue)
                {
                    payload.AwayScore = play.Details.AwayScore.Value;
                }
            }
            else if (eventType == WebhookEventType.PenaltyCommitted)
            {
                payload.Details.Player = GetPlayerName(play.Details.CommittedByPlayerId, playByPlay);
                payload.Details.JerseyNumber = GetJerseyNumber(play.Details.CommittedByPlayerId, playByPlay);
                payload.Details.PenaltyType = play.Details.DescKey;
                payload.Details.PenaltyMinutes = play.Details.Duration;
            }
        }

        return payload;
    }

    /// <summary>
    /// Creates a base webhook payload from landing data.
    /// </summary>
    private static WebhookPayload CreateBasePayload(WebhookEventType eventType, GameLandingResponse landing)
    {
        return new WebhookPayload
        {
            EventType = eventType.ToString(),
            Timestamp = DateTime.UtcNow,
            GameId = landing.Id,
            Period = landing.PeriodDescriptor?.Number ?? 1,
            TimeInPeriod = landing.Clock?.TimeRemaining ?? "20:00",
            HomeTeam = landing.HomeTeam.Abbrev,
            AwayTeam = landing.AwayTeam.Abbrev,
            HomeScore = landing.HomeTeam.Score,
            AwayScore = landing.AwayTeam.Score
        };
    }

    /// <summary>
    /// Gets the team abbreviation from a team ID.
    /// </summary>
    private static string? GetTeamAbbrevFromId(int? teamId, PlayByPlayResponse playByPlay)
    {
        if (!teamId.HasValue)
        {
            return null;
        }

        if (playByPlay.HomeTeam.Id == teamId.Value)
        {
            return playByPlay.HomeTeam.Abbrev;
        }

        if (playByPlay.AwayTeam.Id == teamId.Value)
        {
            return playByPlay.AwayTeam.Abbrev;
        }

        return null;
    }

    /// <summary>
    /// Gets a player name from a player ID.
    /// </summary>
    private static string? GetPlayerName(int? playerId, PlayByPlayResponse playByPlay)
    {
        if (!playerId.HasValue || playByPlay.RosterSpots == null)
        {
            return null;
        }

        var player = playByPlay.RosterSpots.FirstOrDefault(p => p.PlayerId == playerId.Value);
        if (player == null)
        {
            return null;
        }

        return $"{player.FirstName.Default} {player.LastName.Default}";
    }

    /// <summary>
    /// Gets a player's jersey number from a player ID.
    /// </summary>
    private static int? GetJerseyNumber(int? playerId, PlayByPlayResponse playByPlay)
    {
        return playByPlay.RosterSpots?.FirstOrDefault(p => p.PlayerId == playerId)?.SweaterNumber;
    }
}
