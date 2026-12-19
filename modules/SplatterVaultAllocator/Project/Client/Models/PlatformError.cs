using Newtonsoft.Json;

namespace SplatterVaultAllocatorModule.Client.Models;

/// <summary>
/// A SplatterVault refusal: <c>{ name, message, status, code?, errors }</c>. The rate limiter answers
/// <c>{ success: false, error }</c> instead, so <see cref="Error"/> is read too.
/// </summary>
public class PlatformError
{
	[JsonProperty("name")]
	public string? Name { get; set; }

	[JsonProperty("message")]
	public string? Message { get; set; }

	[JsonProperty("code")]
	public string? Code { get; set; }

	[JsonProperty("error")]
	public string? Error { get; set; }
}
