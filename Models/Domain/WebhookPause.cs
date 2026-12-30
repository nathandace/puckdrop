namespace PuckDrop.Models.Domain;

/// <summary>
/// Silences all of a team's webhooks without changing which rules are enabled.
/// </summary>
public class WebhookPause
{
    /// <summary>
    /// Gets or sets the team abbreviation. A team has at most one pause.
    /// </summary>
    public required string TeamAbbrev { get; set; }

    /// <summary>
    /// Gets or sets the only game the pause applies to, or null when it lasts until resumed.
    /// </summary>
    public int? GameId { get; set; }

    /// <summary>
    /// Gets or sets when the pause was set.
    /// </summary>
    public DateTime PausedAt { get; set; }
}
