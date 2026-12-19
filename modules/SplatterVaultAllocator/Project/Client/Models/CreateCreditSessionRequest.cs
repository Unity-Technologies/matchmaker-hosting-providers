using System.Collections.Generic;
using Newtonsoft.Json;

namespace SplatterVaultAllocatorModule.Client.Models;

/// <summary>
/// Body of <c>POST /credits/sessions</c> (the API's <c>CreateCreditSessionRequest</c>). Only the fields the allocator
/// sends; nulls are left out.
/// </summary>
public class CreateCreditSessionRequest
{
	/// <summary>The game's key from the SplatterVault game console.</summary>
	[JsonProperty("gameTypeConfigKey")]
	public required string GameTypeConfigKey { get; set; }

	/// <summary>An area id (such as <c>us-east</c>) or a region code (such as <c>NYC3</c>).</summary>
	[JsonProperty("region")]
	public required string Region { get; set; }

	[JsonProperty("friendlyName")]
	public required string FriendlyName { get; set; }

	/// <summary>The players' addresses (at most 32, never stored); only used with an area or AUTO.</summary>
	[JsonProperty("playerIps", NullValueHandling = NullValueHandling.Ignore)]
	public List<string>? PlayerIps { get; set; }

	/// <summary>Launch-argument values keyed by the exact flag declared on the game's Arguments tab.</summary>
	[JsonProperty("environmentVariables", NullValueHandling = NullValueHandling.Ignore)]
	public Dictionary<string, string>? EnvironmentVariables { get; set; }

	[JsonProperty("serverSizeId", NullValueHandling = NullValueHandling.Ignore)]
	public int? ServerSizeId { get; set; }

	[JsonProperty("channel", NullValueHandling = NullValueHandling.Ignore)]
	public string? Channel { get; set; }

	/// <summary>Stop after this many minutes with no connections (5-1440).</summary>
	[JsonProperty("idleTimeoutMinutes", NullValueHandling = NullValueHandling.Ignore)]
	public int? IdleTimeoutMinutes { get; set; }

	/// <summary>Stop the session when the game process exits.</summary>
	[JsonProperty("autoDestroyOnProcessExit", NullValueHandling = NullValueHandling.Ignore)]
	public bool? AutoDestroyOnProcessExit { get; set; }
}
