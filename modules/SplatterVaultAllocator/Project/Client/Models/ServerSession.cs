using System;
using System.Collections.Generic;
using System.Net;
using Newtonsoft.Json;

namespace SplatterVaultAllocatorModule.Client.Models;

/// <summary>
/// The fields of the API's <c>ServerSession</c> the allocator reads (answer of <c>POST /credits/sessions</c>,
/// <c>GET /credits/sessions</c> and <c>GET /game-sessions/{id}</c>). Other fields are ignored.
/// </summary>
public class ServerSession
{
	public const string StatusActive = "Active";
	public const string StatusPending = "Pending";
	public const string StatusScheduled = "Scheduled";
	public const string StatusNotActive = "Not Active";

	[JsonProperty("id")]
	public long Id { get; set; }

	/// <summary>Pending, Scheduled, Active or Not Active.</summary>
	[JsonProperty("status")]
	public string? Status { get; set; }

	[JsonProperty("friendlyName")]
	public string? FriendlyName { get; set; }

	/// <summary>The game's id. The session never carries the game key, so this is how a session's game is told apart.</summary>
	[JsonProperty("gameTypeConfigId")]
	public long? GameTypeConfigId { get; set; }

	/// <summary>The game's internal name.</summary>
	[JsonProperty("gameType")]
	public string? GameType { get; set; }

	/// <summary>The region code the server runs in (never an area).</summary>
	[JsonProperty("region")]
	public string? Region { get; set; }

	/// <summary>The server's IP address, once it is up.</summary>
	[JsonProperty("slaveIp")]
	public string? SlaveIp { get; set; }

	[JsonProperty("stopReason")]
	public string? StopReason { get; set; }

	/// <summary>
	/// True once the game server has said it is ready for players: its GAME_READY pattern matched, or it reported a match
	/// in progress. Status Active alone only means the server has an address.
	/// </summary>
	[JsonProperty("ready")]
	public bool? Ready { get; set; }

	/// <summary>When the game server is expected to be ready by (server up + 300 s, + 300 s more for browser-TLS games). Null until the server is up.</summary>
	[JsonProperty("readyDeadlineAt")]
	public DateTimeOffset? ReadyDeadlineAt { get; set; }

	/// <summary>How players join. Null until the server has an address.</summary>
	[JsonProperty("connection")]
	public SessionConnection? Connection { get; set; }

	/// <summary>Whether the answer had a <c>ready</c> field at all. Set by the client, never serialized.</summary>
	[JsonIgnore]
	public bool HasReadyField { get; set; } = true;

	/// <summary>The session has ended: status "Not Active", or a stop reason is set.</summary>
	[JsonIgnore]
	public bool IsEnded => Status == StatusNotActive || !string.IsNullOrEmpty(StopReason);

	/// <summary>Still starting: Pending or Scheduled (the statuses <c>DELETE /subscriptions/sessions/{id}</c> accepts).</summary>
	[JsonIgnore]
	public bool IsStarting => !IsEnded && (Status == StatusPending || Status == StatusScheduled);

	/// <summary>
	/// Ready to hand to players: status Active, the game said it is ready (<c>ready == true</c>), and the connection has
	/// a host and a port. With <paramref name="allowReadyDeadlineFallback"/>, a passed <c>readyDeadlineAt</c> (or an answer
	/// with no <c>ready</c> field) counts as ready too. With <paramref name="requireSecureUrl"/>, the connection must also
	/// have its <c>wss://</c> url.
	/// </summary>
	public bool IsReadyForPlayers(DateTimeOffset now, bool allowReadyDeadlineFallback = false, bool requireSecureUrl = false)
	{
		if (Status != StatusActive || IsEnded)
			return false;
		bool gameReady = Ready == true
			|| (allowReadyDeadlineFallback && (!HasReadyField || (ReadyDeadlineAt.HasValue && now > ReadyDeadlineAt.Value)));
		return gameReady
			&& !string.IsNullOrEmpty(Connection?.Host)
			&& Connection!.PrimaryPort.GetValueOrDefault() > 0
			&& (!requireSecureUrl || !string.IsNullOrEmpty(Connection.Url));
	}

	/// <summary>True when <paramref name="text"/> is an IPv4 or IPv6 literal (not a host name).</summary>
	public static bool IsIpLiteral(string? text) =>
		!string.IsNullOrWhiteSpace(text) && (text.Contains('.') || text.Contains(':')) && IPAddress.TryParse(text.Trim(), out _);
}

/// <summary>The API's <c>SessionConnection</c>: how players join the server.</summary>
public class SessionConnection
{
	/// <summary>The address players connect to: a host name or an IP address.</summary>
	[JsonProperty("host")]
	public string? Host { get; set; }

	/// <summary>The port players join on.</summary>
	[JsonProperty("primaryPort")]
	public int? PrimaryPort { get; set; }

	/// <summary>Every port the game shows to players.</summary>
	[JsonProperty("ports")]
	public List<SessionPort>? Ports { get; set; }

	/// <summary>Browser games only: the <c>wss://</c> address, once the server has its certificate.</summary>
	[JsonProperty("url")]
	public string? Url { get; set; }

	/// <summary>The session's join code.</summary>
	[JsonProperty("code")]
	public string? Code { get; set; }

	/// <summary>The password players type to join, or null.</summary>
	[JsonProperty("password")]
	public string? Password { get; set; }
}

/// <summary>One entry of <c>connection.ports</c>.</summary>
public class SessionPort
{
	/// <summary>The port id from the game config, such as "game", "query" or "rcon".</summary>
	[JsonProperty("id")]
	public string? Id { get; set; }

	[JsonProperty("port")]
	public int? Port { get; set; }
}
