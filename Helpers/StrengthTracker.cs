using PuckDrop.Models.Api;
using PuckDrop.Models.Domain;

namespace PuckDrop.Helpers;

/// <summary>
/// A power play or goalie change found in a game's play-by-play.
/// </summary>
/// <param name="Type">The event type.</param>
/// <param name="IsHome">True when the event belongs to the home team.</param>
/// <param name="Ordinal">Which occurrence this is for the team in this game (1 = first).</param>
/// <param name="Strength">Skaters for the event's team versus the opponent, e.g. "5v4".</param>
/// <param name="Play">The play on which the change was seen.</param>
public record StrengthChange(WebhookEventType Type, bool IsHome, int Ordinal, string Strength, Play Play);

/// <summary>
/// Works out power plays and goalie pulls from the situation code the NHL stamps on every play.
/// The code's digits are: away goalie in net, away skaters, home skaters, home goalie in net.
/// "1451" is a home power play; "0651" is the away team skating 6v5 with its goalie pulled.
/// </summary>
public static class StrengthTracker
{
    private const int PeriodEndCode = 521;
    private const int GameEndCode = 524;

    /// <summary>
    /// Gets every power play and goalie change so far, in order. The whole game is re-read on each
    /// call, so nothing is lost between polls and a power play that spans two periods counts once.
    /// </summary>
    /// <param name="plays">The game's plays, in order.</param>
    /// <returns>The changes in the order they happened.</returns>
    public static List<StrengthChange> GetChanges(IEnumerable<Play> plays)
    {
        var changes = new List<StrengthChange>();
        var counts = new Dictionary<(WebhookEventType, bool), int>();
        var advantage = new Dictionary<bool, int> { [true] = 0, [false] = 0 };
        var pulled = new Dictionary<bool, bool> { [true] = false, [false] = false };

        foreach (var play in plays)
        {
            // Codes on period/game end plays are unreliable, and a shootout has no strength
            if (play.TypeCode is PeriodEndCode or GameEndCode
                || play.PeriodDescriptor?.PeriodType == "SO"
                || !TryParse(play.SituationCode, out var awayGoalieIn, out var awaySkaters, out var homeSkaters, out var homeGoalieIn))
            {
                continue;
            }

            // The extra attacker for a pulled goalie is not a man advantage
            var homeEdge = (homeSkaters - (homeGoalieIn ? 0 : 1)) - (awaySkaters - (awayGoalieIn ? 0 : 1));

            foreach (var isHome in new[] { false, true })
            {
                var strength = isHome ? $"{homeSkaters}v{awaySkaters}" : $"{awaySkaters}v{homeSkaters}";
                var edge = Math.Max(0, isHome ? homeEdge : -homeEdge);
                var goaliePulled = !(isHome ? homeGoalieIn : awayGoalieIn);

                // A growing advantage (5v4 to 5v3) is another power play, as the NHL counts it
                if (edge > advantage[isHome])
                {
                    Add(WebhookEventType.PowerPlayStart, isHome, strength, play);
                }
                else if (edge == 0 && advantage[isHome] > 0)
                {
                    Add(WebhookEventType.PowerPlayEnd, isHome, strength, play);
                }

                if (goaliePulled != pulled[isHome])
                {
                    Add(goaliePulled ? WebhookEventType.GoaliePulled : WebhookEventType.GoalieReturned, isHome, strength, play);
                }

                advantage[isHome] = edge;
                pulled[isHome] = goaliePulled;
            }
        }

        return changes;

        void Add(WebhookEventType type, bool isHome, string strength, Play play)
        {
            var ordinal = counts[(type, isHome)] = counts.GetValueOrDefault((type, isHome)) + 1;
            changes.Add(new StrengthChange(type, isHome, ordinal, strength, play));
        }
    }

    /// <summary>
    /// Parses a situation code, rejecting penalty shots (fewer than three skaters a side).
    /// </summary>
    private static bool TryParse(
        string? code, out bool awayGoalieIn, out int awaySkaters, out int homeSkaters, out bool homeGoalieIn)
    {
        awayGoalieIn = homeGoalieIn = true;
        awaySkaters = homeSkaters = 0;

        if (code is not { Length: 4 } || !code.All(char.IsAsciiDigit))
        {
            return false;
        }

        awayGoalieIn = code[0] != '0';
        awaySkaters = code[1] - '0';
        homeSkaters = code[2] - '0';
        homeGoalieIn = code[3] != '0';
        return awaySkaters >= 3 && homeSkaters >= 3;
    }
}
