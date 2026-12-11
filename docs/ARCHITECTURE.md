# ARCHITECTURE.md — Quadra API

How the backend is actually built and hosted. The original AWS design (ECS workers, SQS,
Cognito, Redis) is in `docs/archive/ARCHITECTURE-aws-original.md` for reference only.

## Shape

One ASP.NET Core process (API + SignalR hub) and one PostgreSQL/PostGIS database.
Hosted: Docker containers on Render plus Neon. `quadra-api-prd` follows `main`
(`api.quadra-volei.app`); `quadra-api-dev` follows `dev` (`api-dev.quadra-volei.app`, used by the test APKs).
The free plan sleeps when idle, so the first request after a pause can take up to a minute.

External services, all behind interfaces and all optional at startup except the database:

| Service | Used for | Interface / setting |
| --- | --- | --- |
| Firebase Phone Auth | Phone login (the app sends the SMS, the API validates the Firebase ID token) | `IPhoneVerificationService`, `Auth:PhoneVerification` (`Provider=Firebase`; `Fake` for development and tests) |
| Google Identity | Validating Google ID tokens | `Auth:Google` |
| Cloudflare R2 (S3-compatible) | Photos (profile, card, posts, match covers, ads) by signed URL; bucket layout in `PhotoKeys` (DECISIONS #119) | `Aws:S3` |
| Google Places / Photon | Address search; arena discovery (Google only) | `IPlaceSearchService`, `IVenueSource`, `Places` |

## Modules

Each module is a project `src/Quadra.Modules.<Name>/` with its own DbContext and migrations.

| Module | Responsibility | Tables |
| --- | --- | --- |
| Auth | Login, JWT issuance and validation, refresh tokens | `users`, `refresh_tokens` |
| Matches | Match lifecycle, presence, waiting list, guests, summary | `matches`, `match_presences`, `waiting_list`, `match_guests`, `match_summaries`, `match_summary_players`, `match_summary_sets` |
| InGame | Teams, scoreboard, MVP vote | `teams`, `team_members`, `scoreboards`, `scoreboard_sets`, `mvp_votings`, `mvp_votes`, `player_match_stats` |
| Profile | Player identity, stats, history, card, feedback, Rede (posts, likes, comments, follows), friends' activity | `player_profiles`, `player_stats`, `player_match_history`, `player_cards`, `feedback`, `posts`, `post_likes`, `post_comments`, `follows`, `activities` |
| Gamification | Points, group ranking and the season pass (computed from `point_transactions`, no table of its own) | `point_transactions`, `group_rankings` |
| Geo | Nearby matches, address search, arenas on the map, self-service ads | `venues`, `venue_areas` (Google candidate cache), `arenas`, `arena_places` (curated arenas), `ads`, `ad_views`; reads `matches` read-only |
| Realtime | SignalR hub `/hubs/match` | none (groups in memory) |
| Notifications | In-app notifications, push tokens and preferences; sends through Expo Push (`INotificationSender` for the other modules) | `notifications`, `push_tokens`, `notification_preferences` |

## Boundaries

- A module never reads another module's tables; no cross-module JOINs. Geo's read-only access
  to `matches` is the only exception.
- Cross-module foreign keys: only `matches.arena_id` → `arenas`. Matches owns the column; the key is
  created by the Geo migration `CreateArenas`, which needs the Matches migration `AddMatchArena` first
  (startup migrates Geo last). Neither EF model knows the key (DECISIONS #91).
- Modules talk through interfaces in `Quadra.Shared` (for example `IPlayerSummaryReader`, or `IArenaReader`
  for Matches to link a game to a Geo arena) or
  through events.

## Events

`IEventPublisher` is `InProcessEventPublisher`: publishing runs the `IEventHandler<T>`
implementations in `src/Quadra.Api/Events` inside the same request.

| Event | Handler effect |
| --- | --- |
| `UserRegistered` | Creates the empty player profile |
| `MatchSummaryGenerated` | Updates player stats and history; awards ranking points; records "finished" activities |
| `MatchStarted` | Records "started" activities (open matches) |
| `MvpAwarded` | Records the MVP activity (open matches) |
| `PlayerLevelUp` | Published by Profile when a level number rises; records the "level up" activity |

Trade-off: a handler that fails is logged and not retried (no outbox). Nothing runs in the
background except the confirmation-window sweeper (`Matches:WindowSweepSeconds`); matches are
also synced on every request that touches them, because the host sleeps.

## Real-time

Clients call `JoinMatchRoom` / `LeaveMatchRoom` and receive `ScoreboardUpdated` /
`PresenceUpdated`. The message is only a signal: clients re-read the state over REST.
Running more than one instance would require a backplane first.

## Naming

- Projects and namespaces: `Quadra.<Layer>.<Name>`
- Tables `snake_case_plural`, columns `snake_case`
- Routes `/api/v1/<resource>`, kebab-case when compound
- Events `<Entity><Action>` in PascalCase
