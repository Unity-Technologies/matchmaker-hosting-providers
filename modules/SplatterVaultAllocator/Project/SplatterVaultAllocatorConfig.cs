using System;
using System.Collections.Generic;

namespace SplatterVaultAllocatorModule;

/// <summary>
/// Configuration for the SplatterVault allocator. Register an instance of this class
/// as a singleton in <see cref="ModuleConfig.Setup"/> to control allocator behavior.
/// See CONFIGURATION.md for every setting.
/// </summary>
public class SplatterVaultAllocatorConfig
{
    /// <summary>The placeholder <see cref="GameKey"/> value. Allocate refuses to run until it is replaced.</summary>
    public const string GameKeyPlaceholder = "your-game-key";

    /// <summary>
    /// Longest <c>friendlyName</c> the allocator sends. The create route has no limit of its own; 255 is the
    /// SplatterVault rename limit, so a name sent here can always be shown and edited in the dashboard.
    /// </summary>
    public const int MaxFriendlyNameLength = 255;

    /// <summary>Most player addresses the create route accepts in <c>playerIps</c>.</summary>
    public const int MaxPlayerIps = 32;

    /// <summary>
    /// The SplatterVault API base URL, without a trailing slash. Must be https (http only for localhost or 127.0.0.1),
    /// since the API key travels with every request.
    /// </summary>
    public string ApiBaseUrl { get; set; } = "https://splattervault.com/rest";

    /// <summary>
    /// Required. Your game's key, from the SplatterVault game console (sent as <c>gameTypeConfigKey</c>).
    /// Allocate returns an error while this is empty or still <see cref="GameKeyPlaceholder"/>.
    /// </summary>
    public string GameKey { get; set; } = GameKeyPlaceholder;

    /// <summary>
    /// Where to start the server when neither <see cref="AreaByRegion"/> nor <see cref="AreaByPool"/> matches.
    /// An area id such as <c>"us-east"</c> or <c>"europe"</c> (the best available region in that area, picked from the
    /// players' addresses when there are any), or a region code such as <c>"NYC3"</c>.
    /// </summary>
    public string DefaultArea { get; set; } = "us-east";

    /// <summary>
    /// Priority 1: maps the value Unity Matchmaker puts in <c>MatchProperties["Region"]</c> (a QoS region name or id)
    /// to a SplatterVault area id or region code. An empty or unmapped Region falls through to <see cref="AreaByPool"/>.
    /// Keys are matched ignoring case, also in a dictionary you replace this one with.
    /// </summary>
    public Dictionary<string, string> AreaByRegion { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Priority 2: maps a Unity Matchmaker pool name to a SplatterVault area id or region code. Use it with one
    /// pool per region in your queue. An unmapped pool falls through to <see cref="DefaultArea"/>. Keys are matched
    /// ignoring case, also in a dictionary you replace this one with.
    /// </summary>
    public Dictionary<string, string> AreaByPool { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The key in each player's ticket <c>CustomData</c> that holds the player's public IP address. Up to 32 valid
    /// addresses are sent as <c>playerIps</c> (repeats included: each counts as one more player there), so SplatterVault
    /// picks the region of the area nearest the players. Without any, a server in an area is placed from Cloud Code's
    /// own address. Null turns this off.
    /// </summary>
    public string? PlayerIpCustomDataKey { get; set; } = "player_ip";

    /// <summary>
    /// Optional launch argument that receives the Unity match id, such as <c>"-matchId"</c>. It must be declared on
    /// your game's Arguments tab in the SplatterVault game console: SplatterVault ignores flags the game does not declare.
    /// </summary>
    public string? MatchIdArgument { get; set; }

    /// <summary>
    /// Static launch-argument values sent with every server, keyed by the exact flag declared on the game's Arguments tab.
    /// </summary>
    public Dictionary<string, string> ExtraArguments { get; set; } = new();

    /// <summary>Optional server size id (the game's default size when null).</summary>
    public int? ServerSizeId { get; set; }

    /// <summary>Optional build channel (a rooms channel) whose build the server runs.</summary>
    public string? Channel { get; set; }

    /// <summary>
    /// Stop a server after this many minutes with no players connected (5 to 1440). A safety net for a server whose
    /// match never started.
    /// </summary>
    public int IdleTimeoutMinutes { get; set; } = 15;

    /// <summary>End the session when your game server process exits.</summary>
    public bool AutoDestroyOnProcessExit { get; set; } = true;

    /// <summary>
    /// The session name is this prefix plus the Unity match id (cut to <see cref="MaxFriendlyNameLength"/>). It is also
    /// how Allocate finds a session it already started for the match, so keep it stable.
    /// </summary>
    public string FriendlyNamePrefix { get; set; } = "mm-";

    /// <summary>
    /// How long Poll waits for the server to be ready, counted from the allocation's creation. After this, Poll stops
    /// the session (Active) or deletes it (still Pending), best effort, and returns an error. Set your Matchmaker
    /// pool's ticket <c>timeoutSeconds</c> to at least this: the clean-up runs only while Matchmaker still polls.
    /// With <see cref="AllowReadyDeadlineFallback"/> on, Poll waits longer for a server that is up (see there).
    /// </summary>
    public int MaxAllocationSeconds { get; set; } = 300;

    /// <summary>
    /// Off (the default): Poll hands out a server only once the game said it is ready (<c>ready == true</c>: its Ready
    /// Pattern matched). On: also once its <c>readyDeadlineAt</c> (server up + 300 s, + 300 s more for browser-TLS games)
    /// has passed, or when the API sends no <c>ready</c> field. Players may then get a server that is not accepting them yet.
    /// That deadline always falls after <see cref="MaxAllocationSeconds"/> (300 s by default), so with this on Poll keeps
    /// waiting for a server that is up until 15 s past its deadline, at most 15 minutes past <see cref="MaxAllocationSeconds"/>.
    /// Matchmaker stops polling at the ticket <c>timeoutSeconds</c>: set it to about 420 (720 for browser-TLS games), or
    /// the fallback never fires and the server runs until <see cref="IdleTimeoutMinutes"/> stops it.
    /// </summary>
    public bool AllowReadyDeadlineFallback { get; set; }

    /// <summary>
    /// On (the default): when <c>connection.host</c> is a host name, players get the server's IP address instead (Unity
    /// clients on an IpPort assignment need an IP). The host name is always in the assignment's <c>customData["host"]</c>.
    /// </summary>
    public bool PreferIpAddress { get; set; } = true;

    /// <summary>
    /// Browser games: Poll waits until the session has its <c>wss://</c> address (<c>connection.url</c>) and passes it in
    /// <c>customData["url"]</c>. Off by default.
    /// </summary>
    public bool RequireSecureUrl { get; set; }

    /// <summary>
    /// Timeout of one SplatterVault request, in seconds. Every call of one invocation also shares a 12-second budget
    /// (below Cloud Code's 15-second limit), so a request never runs past what is left of it.
    /// </summary>
    public int RequestTimeoutSeconds { get; set; } = 10;
}
