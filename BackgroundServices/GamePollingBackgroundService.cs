using Microsoft.Extensions.Options;
using PuckDrop.Configuration;
using PuckDrop.Services;
using PuckDrop.State;

namespace PuckDrop.BackgroundServices;

/// <summary>
/// Background service that polls NHL API for live game updates.
/// Polls when:
/// - A viewer is watching a game detail page
/// - Any team with webhook rules has a live game
/// </summary>
public class GamePollingBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly GameStateContainer _gameState;
    private readonly ILogger<GamePollingBackgroundService> _logger;
    private readonly NhlApiOptions _options;
    private readonly WebhookOptions _webhookOptions;

    private TimeSpan PollingInterval => TimeSpan.FromSeconds(_options.Polling.ActiveIntervalSeconds);
    private TimeSpan IdleInterval => TimeSpan.FromSeconds(_options.Polling.IdleIntervalSeconds);
    private TimeSpan LiveGameCheckInterval => TimeSpan.FromSeconds(_options.Polling.LiveGameCheckIntervalSeconds);

    private DateTime _lastLiveGameCheck = DateTime.MinValue;
    private DateTime _lastCleanup = DateTime.MinValue;
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(6);
    // Dictionary of team abbreviation -> live game ID for teams with webhook rules
    private readonly Dictionary<string, int> _webhookTeamLiveGames = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="GamePollingBackgroundService"/> class.
    /// </summary>
    /// <param name="scopeFactory">The service scope factory.</param>
    /// <param name="gameState">The game state container.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="options">The NHL API configuration options.</param>
    /// <param name="webhookOptions">The webhook configuration options.</param>
    public GamePollingBackgroundService(
        IServiceScopeFactory scopeFactory,
        GameStateContainer gameState,
        ILogger<GamePollingBackgroundService> logger,
        IOptions<NhlApiOptions> options,
        IOptions<WebhookOptions> webhookOptions)
    {
        _scopeFactory = scopeFactory;
        _gameState = gameState;
        _logger = logger;
        _options = options.Value;
        _webhookOptions = webhookOptions.Value;
    }

    /// <summary>
    /// Executes the background polling service.
    /// </summary>
    /// <param name="stoppingToken">Cancellation token.</param>
    /// <returns>Task representing the async operation.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Game polling service started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var hasViewers = _gameState.ActiveViewers > 0;
                var hasGame = _gameState.CurrentGameId.HasValue;

                // Check for webhook teams' live games periodically
                if (DateTime.UtcNow - _lastLiveGameCheck > LiveGameCheckInterval)
                {
                    await CheckWebhookTeamsLiveGamesAsync(stoppingToken);
                    await SendPreGameRemindersAsync(stoppingToken);
                    _lastLiveGameCheck = DateTime.UtcNow;
                }

                // Periodic cleanup of old logs (every 6 hours)
                if (DateTime.UtcNow - _lastCleanup > CleanupInterval)
                {
                    await CleanupOldDataAsync(stoppingToken);
                    _lastCleanup = DateTime.UtcNow;
                }

                // Always process webhook events for teams with live games
                if (_webhookTeamLiveGames.Count > 0)
                {
                    await PollWebhookTeamGamesAsync(stoppingToken);
                }

                if (hasGame && hasViewers)
                {
                    // Check if game is finished - don't continuously poll completed games
                    var isFinished = _gameState.Landing?.GameState is "FINAL" or "OFF";

                    if (isFinished)
                    {
                        // Game is finished and we have the data - no need to keep polling it,
                        // but keep pace for any live webhook games
                        await Task.Delay(_webhookTeamLiveGames.Count > 0 ? PollingInterval : IdleInterval, stoppingToken);
                        continue;
                    }

                    // Poll for live/in-progress games (or initial load when Landing is null)
                    await PollGameDataAsync(stoppingToken);
                    await Task.Delay(PollingInterval, stoppingToken);
                }
                else if (_webhookTeamLiveGames.Count > 0)
                {
                    // No viewers, but teams with webhooks have live games - already polled above
                    await Task.Delay(PollingInterval, stoppingToken);
                }
                else
                {
                    // No active game, poll less frequently
                    await Task.Delay(IdleInterval, stoppingToken);
                }
            }
            catch (TaskCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Service is stopping, exit gracefully
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during game polling");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }

        _logger.LogInformation("Game polling service stopped");
    }

    /// <summary>
    /// Polls the NHL API for current game data.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task PollGameDataAsync(CancellationToken cancellationToken)
    {
        var gameId = _gameState.CurrentGameId;
        if (!gameId.HasValue)
        {
            return;
        }

        // Don't poll finished games - they won't change
        if (!_gameState.IsLive && _gameState.Landing?.GameState is "FINAL" or "OFF")
        {
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var nhlApiClient = scope.ServiceProvider.GetRequiredService<INhlApiClient>();

        // Only invalidate cache for live games
        if (_gameState.IsLive)
        {
            nhlApiClient.InvalidateLiveGameCache(gameId.Value);
        }

        // Fetch all data in parallel
        var landingTask = nhlApiClient.GetGameLandingAsync(gameId.Value, cancellationToken);
        var playByPlayTask = nhlApiClient.GetPlayByPlayAsync(gameId.Value, cancellationToken);
        var boxscoreTask = nhlApiClient.GetBoxscoreAsync(gameId.Value, cancellationToken);

        await Task.WhenAll(landingTask, playByPlayTask, boxscoreTask);

        // Results are already available after WhenAll - use .Result since tasks are completed
        var landing = landingTask.Result;
        var playByPlay = playByPlayTask.Result;
        var boxscore = boxscoreTask.Result;

        // Update state
        _gameState.UpdateAll(landing, playByPlay, boxscore, shiftChart: null);

        // Process events for webhooks
        if (landing != null && playByPlay != null)
        {
            var eventProcessingService = scope.ServiceProvider.GetRequiredService<IEventProcessingService>();
            var eventsProcessed = await eventProcessingService.ProcessGameEventsAsync(
                gameId.Value, playByPlay, landing, cancellationToken);

            if (eventsProcessed > 0)
            {
                _logger.LogDebug("Processed {Count} webhook events for game {GameId}",
                    eventsProcessed, gameId.Value);
            }
        }

        _logger.LogDebug(
            "Updated game {GameId} - State: {State}, Score: {AwayScore}-{HomeScore}",
            gameId.Value,
            landing?.GameState ?? "Unknown",
            landing?.AwayTeam.Score ?? 0,
            landing?.HomeTeam.Score ?? 0);
    }

    /// <summary>
    /// Checks for live games for all teams that have webhook rules. Teams whose rules are all disabled
    /// are followed too, so that re-enabling one mid-game does not fire everything it missed.
    /// Uses the scoreboard API which is not cached to get real-time game states.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task CheckWebhookTeamsLiveGamesAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var webhookRuleService = scope.ServiceProvider.GetRequiredService<IWebhookRuleService>();
        var nhlApiClient = scope.ServiceProvider.GetRequiredService<INhlApiClient>();

        var teamsWithWebhooks = await webhookRuleService.GetTeamsWithRulesAsync(cancellationToken);
        if (teamsWithWebhooks.Count == 0)
        {
            _webhookTeamLiveGames.Clear();
            return;
        }

        // Use scoreboard API for real-time game states (not cached like schedule)
        // Invalidate scoreboard cache to ensure fresh data
        nhlApiClient.InvalidateScoreboardCache();
        var scoreboard = await nhlApiClient.GetScoreboardAsync(cancellationToken);

        if (scoreboard?.Games == null || scoreboard.Games.Count == 0)
        {
            _webhookTeamLiveGames.Clear();
            return;
        }

        var teamsToRemove = new List<string>(_webhookTeamLiveGames.Keys);
        var teamsWithWebhooksSet = new HashSet<string>(teamsWithWebhooks);

        // Check all games in the scoreboard for live games involving webhook teams
        foreach (var game in scoreboard.Games)
        {
            // A game already being followed stays until PollWebhookTeamGamesAsync has handled its final result
            var isLive = game.GameState is "LIVE" or "CRIT" or "OVER";
            if (!isLive && !_webhookTeamLiveGames.ContainsValue(game.Id)) continue;

            // Check if home or away team has webhook rules
            var homeAbbrev = game.HomeTeam?.Abbrev;
            var awayAbbrev = game.AwayTeam?.Abbrev;

            if (homeAbbrev != null && teamsWithWebhooksSet.Contains(homeAbbrev))
            {
                teamsToRemove.Remove(homeAbbrev);
                if (!_webhookTeamLiveGames.TryGetValue(homeAbbrev, out var existingGameId) || existingGameId != game.Id)
                {
                    _logger.LogInformation(
                        "Team {Team} has live game {GameId} - starting webhook polling",
                        homeAbbrev, game.Id);
                    _webhookTeamLiveGames[homeAbbrev] = game.Id;
                }
            }

            if (awayAbbrev != null && teamsWithWebhooksSet.Contains(awayAbbrev))
            {
                teamsToRemove.Remove(awayAbbrev);
                if (!_webhookTeamLiveGames.TryGetValue(awayAbbrev, out var existingGameId) || existingGameId != game.Id)
                {
                    _logger.LogInformation(
                        "Team {Team} has live game {GameId} - starting webhook polling",
                        awayAbbrev, game.Id);
                    _webhookTeamLiveGames[awayAbbrev] = game.Id;
                }
            }
        }

        // Remove teams that no longer have live games
        foreach (var team in teamsToRemove)
        {
            _logger.LogInformation("Team {Team} game ended - stopping webhook polling", team);
            _webhookTeamLiveGames.Remove(team);
        }
    }

    /// <summary>
    /// Sends the "game starting soon" webhooks for games that are about to start.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task SendPreGameRemindersAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var webhookRuleService = scope.ServiceProvider.GetRequiredService<IWebhookRuleService>();
        var nhlApiClient = scope.ServiceProvider.GetRequiredService<INhlApiClient>();
        var eventProcessingService = scope.ServiceProvider.GetRequiredService<IEventProcessingService>();

        var teams = await webhookRuleService.GetTeamsWithRulesAsync(cancellationToken);
        if (teams.Count == 0)
        {
            return;
        }

        // The schedule is cached for hours, so today's scoreboard wins on start time and postponements
        var scoreboard = await nhlApiClient.GetScoreboardAsync(cancellationToken);
        var now = DateTime.UtcNow;

        foreach (var team in teams)
        {
            var schedule = await nhlApiClient.GetSeasonScheduleAsync(team, nhlApiClient.GetCurrentSeason(), cancellationToken);

            foreach (var game in schedule?.Games ?? [])
            {
                var today = scoreboard?.Games?.FirstOrDefault(g => g.Id == game.Id);
                var startTime = today?.StartTimeUtc ?? game.StartTimeUtc;
                var isOnTime = (today?.GameScheduleState ?? game.GameScheduleState) is "OK" or "";

                if (isOnTime
                    && (today?.GameState ?? game.GameState) is "FUT" or "PRE"
                    && startTime > now
                    && startTime <= now.AddMinutes(_webhookOptions.PreGameReminderMinutes))
                {
                    await eventProcessingService.ProcessGameStartingSoonAsync(
                        game.Id, team, game.HomeTeam.Abbrev, game.AwayTeam.Abbrev, cancellationToken);
                }
            }
        }
    }

    /// <summary>
    /// Polls all webhook team live games for event processing.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task PollWebhookTeamGamesAsync(CancellationToken cancellationToken)
    {
        if (_webhookTeamLiveGames.Count == 0)
        {
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var nhlApiClient = scope.ServiceProvider.GetRequiredService<INhlApiClient>();
        var eventProcessingService = scope.ServiceProvider.GetRequiredService<IEventProcessingService>();

        var teamsToRemove = new List<string>();

        foreach (var (teamAbbrev, gameId) in _webhookTeamLiveGames)
        {
            try
            {
                // Invalidate cache to get fresh data for webhooks
                nhlApiClient.InvalidateLiveGameCache(gameId);

                // We only need landing and play-by-play for webhook processing
                var landingTask = nhlApiClient.GetGameLandingAsync(gameId, cancellationToken);
                var playByPlayTask = nhlApiClient.GetPlayByPlayAsync(gameId, cancellationToken);

                await Task.WhenAll(landingTask, playByPlayTask);

                var landing = landingTask.Result;
                var playByPlay = playByPlayTask.Result;

                // Process events for webhooks
                if (landing != null && playByPlay != null)
                {
                    var eventsProcessed = await eventProcessingService.ProcessGameEventsAsync(
                        gameId, playByPlay, landing, cancellationToken);

                    if (eventsProcessed > 0)
                    {
                        _logger.LogDebug(
                            "Webhook polling: Processed {Count} events for game {GameId} (team {Team})",
                            eventsProcessed, gameId, teamAbbrev);
                    }

                    // Stop only after the final events (game end, win/loss) have been processed
                    if (landing.GameState is "OFF" or "FINAL")
                    {
                        _logger.LogInformation(
                            "Game {GameId} for team {Team} has ended - stopping webhook polling",
                            gameId, teamAbbrev);
                        teamsToRemove.Add(teamAbbrev);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error polling game {GameId} for team {Team}", gameId, teamAbbrev);
            }
        }

        // Remove finished games
        foreach (var team in teamsToRemove)
        {
            _webhookTeamLiveGames.Remove(team);
        }
    }

    /// <summary>
    /// Cleans up old processed events and webhook logs.
    /// </summary>
    private async Task CleanupOldDataAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var eventProcessingService = scope.ServiceProvider.GetRequiredService<IEventProcessingService>();
            var webhookRuleService = scope.ServiceProvider.GetRequiredService<IWebhookRuleService>();

            // Clean up processed events older than 7 days
            var eventsCutoff = DateTime.UtcNow.AddDays(-7);
            var eventsDeleted = await eventProcessingService.CleanupOldEventsAsync(eventsCutoff, cancellationToken);

            // Clean up webhook logs older than 14 days
            var logsDeleted = await webhookRuleService.CleanupOldLogsAsync(14, cancellationToken);

            if (eventsDeleted > 0 || logsDeleted > 0)
            {
                _logger.LogInformation(
                    "Cleanup complete: {EventsDeleted} processed events, {LogsDeleted} webhook logs removed",
                    eventsDeleted, logsDeleted);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during cleanup of old data");
        }
    }
}
