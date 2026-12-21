# SplatterVault Allocator Configuration

Unity Matchmaker (your own UGS matchmaker) asks SplatterVault for a server for each match. This module is the Cloud Code part of that: `Allocate` starts a SplatterVault session for the match, and `Poll` returns its address once your game server says it is ready.

## Prerequisites

- A SplatterVault organization with your game set up (build uploaded, launch arguments declared). See the [SplatterVault developer docs](https://splattervault.com/developers).
- **A GAME_READY pattern on your game** (game console, **Event Tracking** tab, **Manual Editor**, **Add Pattern**, event type `GAME_READY`) that matches a line your server prints once players can join. Poll hands out a server only after that line. The **Ready Pattern** field under Process Configuration is not enough on its own: a server started from a server pool may never see it. Without it, every allocation times out after `MaxAllocationSeconds` (or see `AllowReadyDeadlineFallback`).
- **The assigned port.** If your game uses room ports, put `{{port}}` or `{{slavePort}}` in a launch argument on the game's Arguments tab and listen on that port: it is the port Poll hands to Matchmaker.
- An **organization API key** for this module. In the SplatterVault dashboard, open your organization's API keys, create a key and give it only these permissions:
  - **Create sessions**
  - **Stop own sessions only** (used to stop, or delete while it is still starting, a server that was not ready in time; both need it)

  You can also limit the key to this game and set a concurrency or start-rate limit. The module does not need **Manage pools**.

## Secrets

Add the following secret in the Unity Dashboard under **Administration > Secrets**:

| Secret Name | Description |
|---|---|
| `SPLATTERVAULT_API_KEY` | Your SplatterVault organization API key (`sv_org_...`). |

The key lives only in your UGS Secret Manager. Never put it in a game build, a scene, a prefab or a ScriptableObject: anyone who extracts it can start and stop your servers and spend your credits. The module never logs it or returns it in a message.

## Deploying

The module ships inside the SplatterVault Unity package, under `Integrations~/UnityMatchmaker`. The package cache is read-only and is replaced on updates, so copy the whole `UnityMatchmaker` folder into your own repository first, edit `ModuleConfig` there, and deploy from the folder that contains `modules`:

```sh
ugs deploy modules/SplatterVaultAllocator
```

Per Unity's docs, the UGS CLI's service account needs the **Unity Environments Viewer** and **Cloud Code Editor** roles.

## Settings

All configuration is set in `ModuleConfig.Setup()` in `Project/SplatterVaultAllocator.cs`, where a `SplatterVaultAllocatorConfig` instance is registered with dependency injection. Open that file and edit the values in the config block.

| Setting | Default | What it does |
|---|---|---|
| `GameKey` | `"your-game-key"` | Required: your game's key from the game console. |
| `DefaultArea` | `"us-east"` | Area id or region code when nothing below matches. |
| `AreaByRegion` | empty | QoS region → area or region code (checked first; keys ignore case). |
| `AreaByPool` | empty | Pool name → area or region code (checked second; keys ignore case). |
| `PlayerIpCustomDataKey` | `"player_ip"` | Ticket `CustomData` key with each player's public IP; null turns it off. |
| `MatchIdArgument` | null | Launch argument that receives the match id. |
| `ExtraArguments` | empty | Fixed launch-argument values. |
| `ServerSizeId`, `Channel` | null | Server size and build channel. |
| `IdleTimeoutMinutes` | `15` | A server with no players for this long stops itself. |
| `AutoDestroyOnProcessExit` | `true` | The session ends when your server exits. |
| `FriendlyNamePrefix` | `"mm-"` | Session name = prefix + match id. |
| `MaxAllocationSeconds` | `300` | How long Poll waits for ready before it cleans up and fails. |
| `AllowReadyDeadlineFallback` | `false` | Also hand out a server whose ready deadline has passed (needs a ticket `timeoutSeconds` of about 420; see below). |
| `PreferIpAddress` | `true` | Hand out the server's IP when the connection's host is a host name. |
| `RequireSecureUrl` | `false` | Browser games: wait for the `wss://` address. |
| `RequestTimeoutSeconds` | `10` | Timeout of one SplatterVault request. |
| `ApiBaseUrl` | `https://splattervault.com/rest` | API base; https only (http for localhost). |

### `GameKey` (required)

Your game's key from the SplatterVault game console (sent as `gameTypeConfigKey`). While it is empty or still `"your-game-key"`, every allocation fails with `GameKey is not set`.

### `DefaultArea`

Where servers start when no mapping below matches. Defaults to `"us-east"`. Use an area id (`us-east`, `us-central`, `us-west`, `europe`, `southeast-asia`, `south-asia`, `oceania`, and `latam` only where SplatterVault has enabled it for your game) or a region code such as `"NYC3"`. With an area, SplatterVault picks the best available region inside it (from the players' addresses when they are sent) and the server never leaves that area. `GET /regions/areas` lists the areas your game can use. A `latam` warm pool is set up by SplatterVault (ask us); without one, every `latam` match starts a new server.

### `AreaByRegion` (optional, priority 1)

Maps the value Unity Matchmaker puts in `MatchProperties["Region"]` (a QoS region name or id) to a SplatterVault area id or region code. An empty or unmapped Region falls through to `AreaByPool`. Keys are matched ignoring case, also when you assign a new dictionary.

Per Unity's docs, the Region value comes from Unity's QoS regions. With a host other than Multiplay, check which values your queue actually produces (they can be empty) before you rely on this map; `AreaByPool` does not depend on them.

```csharp
AreaByRegion = new Dictionary<string, string>
{
    { "us-east", "us-east" },
    { "eu-west", "europe"  },
},
```

### `AreaByPool` (optional, priority 2)

Maps a Unity Matchmaker **pool name** to a SplatterVault area id or region code. Use it with one pool per region in your queue. Pools not in the map fall through to `DefaultArea`. Keys are matched ignoring case.

```csharp
AreaByPool = new Dictionary<string, string>
{
    { "na-pool", "us-east" },
    { "eu-pool", "europe"  },
},
```

### `PlayerIpCustomDataKey`

The key in each player's ticket `CustomData` that holds the player's public IP address. Defaults to `"player_ip"`. Up to 32 valid addresses are sent as `playerIps`, repeats included (two players behind one address count twice), so SplatterVault picks the region of the area nearest those players. Addresses are never stored by SplatterVault and never logged by the module. Set to `null` to turn this off.

**Without player addresses, SplatterVault places a server inside an area from Cloud Code's own address, not your players'.** The module logs a warning for each such match. Send `player_ip` in ticket `CustomData`, or map to region codes instead of areas. For the same reason, the region code `"AUTO"` is only used when the match has player addresses; without any, the module uses `DefaultArea` instead.

### `MatchIdArgument` (optional)

A launch argument that receives the Unity match id, for example `"-matchId"`. Declare it on your game's **Arguments** tab in the SplatterVault game console first: SplatterVault ignores flags the game does not declare, without an error.

### `ExtraArguments` (optional)

Fixed launch-argument values sent with every server, keyed by the exact flag declared on the game's Arguments tab. `MatchIdArgument` wins if both name the same flag. As with `MatchIdArgument`, an undeclared flag is ignored without an error. Hidden arguments are accepted only from a key of the organization that owns the game.

```csharp
ExtraArguments = new Dictionary<string, string> { { "-mode", "ranked" } },
```

### `ServerSizeId`, `Channel` (optional)

The server size id (the game's default when `null`) and the build channel whose build the server runs (a rooms channel; the default build when `null`). A warm pool serves a pinned channel or build only when the pool runs that build; otherwise every match starts a new server.

### `IdleTimeoutMinutes`

A server with no players connected for this many minutes stops itself (5 to 1440). Defaults to `15`. A safety net for a server whose match never started.

### `AutoDestroyOnProcessExit`

When `true` (the default), the session ends when your game server process exits. Exit the process when the match is over.

### `FriendlyNamePrefix`

The session name is this prefix plus the match id (cut to 255 characters). Defaults to `"mm-"`. The name is also how the module finds a session it already started for the match, so keep it stable.

### `MaxAllocationSeconds`

How long `Poll` waits for the server to be ready, counted from when the allocation was created. Defaults to `300`. After that, `Poll` stops the session if it is Active, or deletes it if it is still starting, then returns an error.

The clean-up runs only from a Poll call, and Matchmaker stops polling once the ticket times out. **Set the pool's ticket `timeoutSeconds` to at least `MaxAllocationSeconds`**; with a shorter one, a server that was never ready keeps running until `IdleTimeoutMinutes` stops it. A new server takes about a minute or more to boot, so use a warm pool (a SplatterVault server pool with **Auto-claim** on, for the same game, size and area).

### `AllowReadyDeadlineFallback`

Off by default: Poll hands out a server only once the game said it is ready (its GAME_READY pattern matched). When on, Poll also hands out a server whose ready deadline has passed (about 5 minutes after the server is up), and treats an answer with no `ready` field as ready.

Use it only for a game that cannot print a ready line. Players may reach a server that is not accepting them yet, and clients on `MatchmakeSessionAsync` fail outright if the server has not created the match session by then (they do not retry). It also adds the deadline's minutes to every match.

The deadline is 300 seconds after the server is up (600 for a game with browser TLS), so it always falls after `MaxAllocationSeconds` (300 by default). With the fallback on, once the server is up `Poll` keeps waiting past `MaxAllocationSeconds` until 15 seconds after the deadline, at most 15 minutes past `MaxAllocationSeconds`, and only then cleans up. `MaxAllocationSeconds` can stay at 300: it still bounds the wait for a server that never comes up.

Matchmaker stops polling at the ticket `timeoutSeconds`, and the module cannot outlive that. **With the fallback on, set the pool's ticket `timeoutSeconds` to about 420 (7 minutes), or 720 (12 minutes) for a game with browser TLS**: the deadline plus a server that takes up to two minutes to come up. Add more if your servers take longer to come up. With a shorter ticket timeout the fallback never fires: the ticket fails, and the server keeps running until `IdleTimeoutMinutes` stops it.

### `PreferIpAddress`

On by default. A session's connection host can be a host name; Unity clients on an IpPort assignment need an IP address, so the module then hands out the server's IP instead. Turn it off to hand out the host as it is. Either way, `customData["host"]` carries the connection's host.

### `RequireSecureUrl`

Off by default. For browser games: Poll waits until the session has its `wss://` address (`connection.url`) and passes it in `customData["url"]`. Clients connect to that address, never to the IP.

### `RequestTimeoutSeconds`, `ApiBaseUrl`

The timeout of one SplatterVault request (default `10`) and the API base URL (default `https://splattervault.com/rest`). Every call of one invocation also shares a 12-second budget, below Cloud Code's 15-second limit. `ApiBaseUrl` must be https; plain http is refused except for `localhost` and `127.0.0.1`, since the key is sent with every request.

## Example Configuration

```csharp
config.Dependencies.AddSingleton(new SplatterVaultAllocatorConfig
{
    GameKey = "org_MyGame_1700000000000_abcd1234",
    DefaultArea = "us-east",
    AreaByRegion = new Dictionary<string, string>
    {
        { "us-east", "us-east" },
        { "eu-west", "europe" },
    },
    PlayerIpCustomDataKey = "player_ip",
    MatchIdArgument = "-matchId",
    IdleTimeoutMinutes = 15,
    AutoDestroyOnProcessExit = true,
    MaxAllocationSeconds = 300,
    AllowReadyDeadlineFallback = false,
    PreferIpAddress = true,
    RequireSecureUrl = false,
});
```

## Matchmaker Pool Settings

Set the pool's **Match Hosting** to **Cloud Code** with:

| Field | Value |
|---|---|
| Module Name | `SplatterVaultAllocator` |
| Allocate Function Name | `Matchmaker_AllocateServer` |
| Poll Function Name | `Matchmaker_PollAllocation` |

Keep the pool's ticket `timeoutSeconds` at least `MaxAllocationSeconds`; with `AllowReadyDeadlineFallback` on, about 420 (720 for a game with browser TLS).

## How It Works

Every call of one invocation shares a 12-second budget (Cloud Code ends an invocation at 15 seconds), and reading the secret gets at most 3 seconds.

1. **Allocate** reads `SPLATTERVAULT_API_KEY`, resolves the area (QoS Region, then pool, then `DefaultArea`) and collects player IPs.
   - It first lists the key's open sessions (`GET /credits/sessions?status=Pending,Active`, which needs no permission beyond Create sessions) and takes the newest one named `FriendlyNamePrefix + matchId` for this game. Matchmaker may call Allocate again for a match whose first answer it never got; this way that never starts a second server.
   - Otherwise it sends `POST /credits/sessions` and returns `Created` with `AllocationData { sessionId, region, gameKey }`.
   - A create refused with 408, 429 or 503 started nothing: it is sent once more (after the `Retry-After` the API asked for, when that fits in the call). Refused again, or no time to wait: `Error`.
   - If the create gets no usable answer (a timeout, a network error, a 500, 502 or 504, or an answer that cannot be read), the create is **never sent again**. The module waits about a second (the create may still be committing), then looks the session up by name. If that lookup fails or finds nothing, Allocate returns `Error`.
   - Any other refusal returns `Error` with `SplatterVault <status>: <message>`.
2. **Poll** reads `GET /game-sessions/{id}?slim=true`:
   - **Ready**: status Active, `ready` is true (the game said it is ready; status Active alone only means a new server has an address), and the connection has a host and a port (and its `wss://` url, with `RequireSecureUrl`). Poll returns `Allocated` with `AssignmentData.IpPort(ip, port, customData)`, where `customData` is `{ sessionId, host, url?, code?, password?, port_<id>... }`.
   - **Ended** (status Not Active, or a stop reason): `Error` with the stop reason.
   - **Passing failures** (no answer, 408, 429, 5xx): `Pending`, so Matchmaker polls again.
   - **401, 403, 404** and other refusals: `Error`.
   - Past `MaxAllocationSeconds` without being ready: `POST /credits/sessions/{id}/stop` if the session is Active, `DELETE /subscriptions/sessions/{id}` if it is still starting (best effort, within the budget), then `Error`. With `AllowReadyDeadlineFallback`, a session that reports its `readyDeadlineAt` gets until 15 seconds past it (at most 15 minutes past `MaxAllocationSeconds`), and a read that failed gets until that 15-minute limit (the next read decides).

Per Unity's docs, each Allocate and each Poll is a Cloud Code invocation and counts toward your Cloud Code usage.

## Resources

- [SplatterVault developer docs and API reference](https://splattervault.com/developers)
- SplatterVault Unity SDK: `UNITY_MATCHMAKER_INTEGRATION.md` (game server side: match id, ready signal, backfill)
- Support: `/reportbug` in the SplatterVault Discord
