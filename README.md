# Puck Drop

A real-time NHL game tracker with webhook support for home automation. Track your favorite team's games and trigger smart home actions on goals, power plays, and other game events.

## Features

- **Live Game Tracking** - Real-time scores, play-by-play, and game statistics
- **Team Dashboard** - Pick a favorite team and see its schedule, roster, and standings
- **Player Stats** - Detailed player statistics and career information
- **Webhook Integration** - Trigger smart home automations on game events
- **Home Assistant Ready** - Webhooks with team colors, plus an API for dashboards and voice control

## Webhook Events

Configure webhooks to trigger on any of these events:

| Event | Description |
|-------|-------------|
| `GoalScored` | When your team scores |
| `PenaltyCommitted` | When your team takes a penalty |
| `PowerPlayStart` | When your team goes on the power play, or a 5-on-4 becomes a 5-on-3 |
| `PowerPlayEnd` | When your team's power play ends |
| `GoaliePulled` | When your team pulls its goalie for an extra attacker |
| `GoalieReturned` | When your team's goalie returns |
| `PeriodStart` | When a period after the first begins, including overtime |
| `PeriodEnd` | When a period ends |
| `GameStart` | When the game starts (period 1) |
| `GameEnd` | When the game ends |
| `TeamWin` / `TeamLoss` | When the NHL marks the result final |
| `OvertimeStart` / `ShootoutStart` | When overtime or a shootout begins |
| `GameStartingSoon` | 30 minutes before the scheduled start (`PreGameReminderMinutes` in `appsettings.json`) |

Each rule can also wait up to 120 seconds before sending, to match your broadcast or streaming delay.

## Webhook Payload

Webhooks send JSON with game context and team colors for smart lighting. This is a goal in the **Generic** format:

```json
{
  "eventType": "GoalScored",
  "timestamp": "2024-12-09T02:30:00Z",
  "gameId": 2024020001,
  "period": 2,
  "timeInPeriod": "15:30",
  "homeTeam": "STL",
  "awayTeam": "CHI",
  "homeScore": 3,
  "awayScore": 1,
  "details": {
    "team": "STL",
    "player": "Jordan Kyrou",
    "jerseyNumber": 25,
    "assists": ["Robert Thomas"],
    "goalType": null,
    "penaltyType": null,
    "penaltyMinutes": null,
    "strength": null
  },
  "team_colors": [
    { "r": 0, "g": 47, "b": 135 },
    { "r": 252, "g": 181, "b": 20 },
    { "r": 255, "g": 255, "b": 255 }
  ]
}
```

Fields that don't apply to an event are `null`, and `details` itself is `null` for some game and period events.

## Supported Payload Formats

- **Generic** - The JSON shown above, for any webhook consumer
- **Discord** - Rich embeds formatted for Discord webhooks
- **HomeAssistant** - Fields in snake_case under `data`, for example `trigger.json.data.team_colors`, with `event_type` set to a name like `nhl_goalscored`

You can also write your own JSON template for a rule. The form lists the available placeholders.

## Getting Started

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download) (for development)
- No runtime required on deployment target (self-contained builds)

### Development

```bash
# Clone the repository
git clone https://github.com/nathandace/puckdrop.git
cd puckdrop

# Restore dependencies
dotnet restore

# Run in development mode
dotnet run
```

The app will be available at `http://localhost:5056`. The database is created on first run.

### Configuration

The defaults in `appsettings.json` work as they are. The settings you are most likely to change:

| Setting | Default | What it does |
|---------|---------|--------------|
| `ConnectionStrings:DefaultConnection` | `Data Source=nhl.db` | SQLite database file |
| `NhlApi:Polling:ActiveIntervalSeconds` | `3` | How often a live game is checked |
| `NhlApi:Polling:LiveGameCheckIntervalSeconds` | `60` | How often to look for live games and games about to start |
| `Webhooks:PreGameReminderMinutes` | `30` | How long before a game `GameStartingSoon` fires |

Restart the app after changing a setting. Deploying replaces `appsettings.json` on the Pi, so change it in your copy of the project.

## Deployment

### Raspberry Pi

A deployment script is included for a 64-bit Raspberry Pi OS. Run it from Bash (Git Bash works on Windows). Your Pi user needs SSH access and `sudo` without a password.

1. Edit `pi-deploy.sh` and set your Pi's configuration:
   ```bash
   PI_USER="your_username"
   PI_HOST="192.168.1.100"
   PI_PATH="/home/your_username/puckdrop"
   PI_PORT="5050"
   ```

2. Run the deployment:
   ```bash
   bash pi-deploy.sh
   ```

The script will:
- Build a self-contained ARM64 binary (no .NET required on Pi)
- Copy files to your Pi via SCP
- Set up a systemd service for auto-start
- Start the application, keeping the database already on the Pi

The app will then be at `http://YOUR_PI_IP:5050`. If you change `PI_PORT`, also change the port in the script's `fuser` line.

### Service Management

```bash
# Check status
sudo systemctl status puckdrop

# View logs
sudo journalctl -u puckdrop -f

# Restart service
sudo systemctl restart puckdrop

# Stop service
sudo systemctl stop puckdrop
```

## Home Assistant Integration

### Setting Up Webhooks

1. In Home Assistant, go to **Settings > Automations & Scenes > Automations**
2. Create a new automation with a **Webhook** trigger
3. Copy the webhook ID
4. In Puck Drop, go to **Webhooks** and create a new rule:
   - Select your team
   - Choose the event type (e.g., Goal Scored)
   - Set format to **HomeAssistant**
   - Enter your webhook URL: `http://your-ha-ip:8123/api/webhook/YOUR_WEBHOOK_ID`

### Example: Goal Celebration Automation

```yaml
alias: Team Goal Celebration
triggers:
  - trigger: webhook
    webhook_id: "YOUR_WEBHOOK_ID"
    local_only: true
actions:
  # Play goal horn audio on an Amazon Echo (needs the Alexa Media Player integration)
  - action: notify.alexa_media_YOUR_DEVICE
    data:
      message: "<audio src='https://YOUR_URL/local/audio/goal_song.mp3'/>"
      data:
        type: tts

  # Flash lights in team colors
  - variables:
      colors: "{{ trigger.json.data.team_colors }}"

  - repeat:
      count: 60
      sequence:
        - action: light.turn_on
          target:
            entity_id: light.YOUR_RGB_LIGHT
          data:
            rgb_color:
              - "{{ colors[(repeat.index - 1) % (colors | length)].r }}"
              - "{{ colors[(repeat.index - 1) % (colors | length)].g }}"
              - "{{ colors[(repeat.index - 1) % (colors | length)].b }}"
            brightness: 255
        - delay:
            milliseconds: 500
```

### Showing Puck Drop on a Dashboard

Add a **Webpage** card or dashboard with the address `http://YOUR_PI_IP:5050`. If you open Home Assistant over `https`, the browser will block it unless Puck Drop is also served over `https`.

### Dashboard and Voice Control

Puck Drop has a small JSON API. `team` is optional everywhere and defaults to your favorite team.
For full details, and to try requests, open `http://YOUR_PI_IP:5050/swagger`.

| Request | What it does |
|---------|--------------|
| `GET /api/status?team=STL` | Live or next game, and whether webhooks are on |
| `GET /api/schedule?team=STL&count=5` | Live game (if any) and upcoming games |
| `GET /api/webhooks` | Webhook rules and whether each is enabled |
| `POST /api/webhooks/{id}/enable` or `/disable` | Turn one webhook on or off |
| `POST /api/webhooks/{id}/delay?change=1` or `?change=-1` | Make one webhook fire a second later or sooner |
| `POST /api/webhooks/{id}/delay?seconds=25` | Set one webhook's exact delay |
| `POST /api/webhooks/pause-game?team=STL` | Silence webhooks for the live or next game only |
| `POST /api/webhooks/pause?team=STL` | Silence webhooks until resumed |
| `POST /api/webhooks/resume?team=STL` | End either kind of pause |

Pausing leaves each rule's own on/off setting alone, and events missed while paused are not sent later.
Delays stay between 0 and 120 seconds, and a change applies from the next event.
Like the web page, the API has no login, so keep Puck Drop on your home network.

Add this to `configuration.yaml`, with your Puck Drop address, and restart Home Assistant:

```yaml
rest:
  - resource: http://YOUR_PI_IP:5050/api/status
    scan_interval: 30
    sensor:
      - name: Puck Drop Game
        unique_id: puckdrop_game
        value_template: "{{ value_json.game.summary if value_json.game else 'No game' }}"
        json_attributes_path: "$.game"
        json_attributes: [state, startTimeUtc, opponentName, isHome, venue, score, opponentScore]
      - name: Puck Drop Webhook Mode
        unique_id: puckdrop_webhook_mode
        value_template: "{{ value_json.webhooks.mode }}"

rest_command:
  puckdrop_pause:
    url: http://YOUR_PI_IP:5050/api/webhooks/pause
    method: post
  puckdrop_pause_game:
    url: http://YOUR_PI_IP:5050/api/webhooks/pause-game
    method: post
  puckdrop_resume:
    url: http://YOUR_PI_IP:5050/api/webhooks/resume
    method: post

template:
  - switch:
      - name: Hockey Alerts
        unique_id: puckdrop_hockey_alerts
        state: "{{ is_state('sensor.puck_drop_webhook_mode', 'on') }}"
        turn_on:
          - action: rest_command.puckdrop_resume
          - action: homeassistant.update_entity
            target:
              entity_id: sensor.puck_drop_webhook_mode
        turn_off:
          - action: rest_command.puckdrop_pause
          - action: homeassistant.update_entity
            target:
              entity_id: sensor.puck_drop_webhook_mode
```

Expose **Hockey Alerts** to Assist to say "turn off hockey alerts". For just one game, add this automation:

```yaml
alias: Mute hockey for this game
triggers:
  - trigger: conversation
    command:
      - "mute hockey for (this|the|tonight's) game"
      - "no hockey alerts tonight"
actions:
  - action: rest_command.puckdrop_pause_game
  - action: homeassistant.update_entity
    target:
      entity_id: sensor.puck_drop_webhook_mode
  - set_conversation_response: "Okay, hockey alerts are off for this game."
```

## Tech Stack

- **Framework**: ASP.NET Core 10 with Blazor Server
- **Database**: SQLite with Entity Framework Core
- **Data**: The NHL's public web API (api-web.nhle.com), which is not officially documented

## License

MIT License - See [LICENSE](LICENSE) for details.
