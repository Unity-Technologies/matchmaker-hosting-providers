using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SplatterVaultAllocatorModule.Client;
using SplatterVaultAllocatorModule.Client.Models;
using Unity.Services.CloudCode.Apis;
using Unity.Services.CloudCode.Apis.Extensions;
using Unity.Services.CloudCode.Apis.Matchmaker;
using Unity.Services.CloudCode.Core;
using IExecutionContext = Unity.Services.CloudCode.Core.IExecutionContext;
using JsonElement = System.Text.Json.JsonElement;
using JsonValueKind = System.Text.Json.JsonValueKind;

namespace SplatterVaultAllocatorModule;

/// <summary>
/// Module configuration for dependency injection.
/// Edit the <see cref="SplatterVaultAllocatorConfig"/> instance below to configure the allocator
/// for your project: game key, areas, launch arguments and timeouts.
/// </summary>
public class ModuleConfig : ICloudCodeSetup
{
	public void Setup(ICloudCodeConfig config)
	{
		config.AddGameApiClient();
		config.Dependencies.AddSingleton<ISplatterVaultHttpClientFactory, SplatterVaultHttpClientFactory>();

		// ──────────────────────────────────────────────────────────────
		// SplatterVault allocator configuration: edit the values below.
		// ──────────────────────────────────────────────────────────────
		config.Dependencies.AddSingleton(new SplatterVaultAllocatorConfig
		{
			// Required: your game's key from the SplatterVault game console.
			GameKey = SplatterVaultAllocatorConfig.GameKeyPlaceholder,

			// Where servers start when no mapping below matches: an area id (us-east, us-central, us-west,
			// europe, southeast-asia, south-asia, oceania; latam where enabled for your game) or a region code such as NYC3.
			DefaultArea = "us-east",

			// Option A: Unity QoS region (MatchProperties["Region"]) → SplatterVault area or region.
			// AreaByRegion = new Dictionary<string, string>
			// {
			//     { "us-east", "us-east" },
			//     { "eu-west", "europe"  },
			// },

			// Option B: Matchmaker pool name → SplatterVault area or region (one pool per region).
			// AreaByPool = new Dictionary<string, string>
			// {
			//     { "na-pool", "us-east" },
			//     { "eu-pool", "europe"  },
			// },

			// Players' public IPs from ticket CustomData, so SplatterVault picks the region of the area
			// nearest the players. Without them, a server in an area is placed from Cloud Code's own address.
			// Set to null to turn off.
			PlayerIpCustomDataKey = "player_ip",

			// Optional: the launch argument that receives the Unity match id. Declare it on your game's
			// Arguments tab in the SplatterVault game console first; undeclared flags are ignored.
			// MatchIdArgument = "-matchId",

			// Optional: fixed launch-argument values for every server.
			// ExtraArguments = new Dictionary<string, string> { { "-mode", "ranked" } },

			// Optional: server size and build channel.
			// ServerSizeId = 12,
			// Channel = "production",

			// A server with no players for this many minutes stops itself (5-1440).
			IdleTimeoutMinutes = 15,

			// The session ends when your game server process exits.
			AutoDestroyOnProcessExit = true,

			// Poll gives up (and stops or deletes the session) after this many seconds. Set the Matchmaker
			// pool's ticket timeoutSeconds to at least this.
			MaxAllocationSeconds = 300,

			// Your game needs a GAME_READY pattern (Event Tracking tab): Poll hands a server out only once the game said it is ready.
			// Turning this on also hands it out once its ready deadline (server up + 300 s; + 300 s more for browser-TLS
			// games) has passed: Poll then waits for that deadline past MaxAllocationSeconds (at most 15 minutes more).
			// Matchmaker stops polling at the ticket timeout, so set timeoutSeconds to about 420 (720 for browser-TLS
			// games) or the fallback never fires. Players may get a server that is not accepting them yet.
			AllowReadyDeadlineFallback = false,

			// Hand out the server's IP address when the connection's host is a host name.
			PreferIpAddress = true,

			// Browser games: wait for the wss:// address and pass it in customData["url"].
			RequireSecureUrl = false,
		});
	}
}

public class SplatterVaultAllocator(
	IGameApiClient gameApiClient,
	ISplatterVaultHttpClientFactory httpClientFactory,
	SplatterVaultAllocatorConfig allocatorConfig,
	ILogger<SplatterVaultAllocator> logger) : IMatchmakerAllocator
{
	// Secret name: this must match the secret stored in the Unity Dashboard.
	public const string ApiKeySecretName = "SPLATTERVAULT_API_KEY";

	// Cloud Code ends an invocation at 15 s, and a cold start may count toward that. Every call in one invocation
	// shares this budget, so a second call (a lookup, a retry, a clean-up) never pushes the invocation past the limit.
	internal static readonly TimeSpan InvocationBudget = TimeSpan.FromSeconds(12);
	private static readonly TimeSpan MinimumCallTime = TimeSpan.FromSeconds(1);

	// The lookup before a create is a precaution: it gets at most this long.
	private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(3);

	// After a lost create answer, wait this long before looking (the create may still be committing).
	private static readonly TimeSpan RecoveryWait = TimeSpan.FromSeconds(1);

	// What a create keeps back for that look-up: the wait plus one short call.
	private static readonly TimeSpan RecoveryReserve = RecoveryWait + MinimumCallTime;

	// The wait before the one retry of a 408/429/503 create, when SplatterVault sends no Retry-After.
	private static readonly TimeSpan DefaultRetryWait = TimeSpan.FromSeconds(1);

	// With the ready deadline fallback, Poll waits this long past a session's readyDeadlineAt before giving up, so at
	// least one poll sees the deadline passed.
	internal static readonly TimeSpan ReadyDeadlineMargin = TimeSpan.FromSeconds(15);

	// The most the ready deadline fallback waits past MaxAllocationSeconds.
	internal static readonly TimeSpan MaxReadyDeadlineWait = TimeSpan.FromMinutes(15);

	// The statuses a create can leave a session in; lookups look only at these.
	private const string OpenStatuses = "Pending,Active";

	private const int MaxTextLength = 300;

	private static readonly HashSet<string> KnownAreaIds = new(StringComparer.OrdinalIgnoreCase)
	{
		"us-east", "us-central", "us-west", "europe", "southeast-asia", "south-asia", "oceania", "latam",
	};

	// A session carries its game's id (gameTypeConfigId), never its game key. The id of this module's game is learned
	// from the sessions it creates or polls, and from then on a lookup only takes sessions of that game.
	private static readonly ConcurrentDictionary<string, GameIdentity> KnownGames = new(StringComparer.Ordinal);

	private sealed record GameIdentity(long? Id, string? Name);

	/// <summary>The clock every budget and deadline is measured on. Tests replace it.</summary>
	internal TimeProvider Time { get; init; } = TimeProvider.System;

	/// <summary>How the allocator waits (before a retry or a look-up). Tests replace it.</summary>
	internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = (wait, token) => Task.Delay(wait, token);

	/// <summary>The longest the Secret Manager read may take.</summary>
	internal TimeSpan SecretTimeout { get; init; } = TimeSpan.FromSeconds(3);

	internal static void ForgetKnownGames() => KnownGames.Clear();

	[CloudCodeFunction("Matchmaker_AllocateServer")]
	public async Task<AllocateResponse> Allocate(IExecutionContext context, AllocateRequest request)
	{
		var budget = new Budget(Time);
		var matchId = request?.MatchId ?? "";
		string? apiKey = null;
		try
		{
			if (string.IsNullOrWhiteSpace(matchId))
			{
				logger.LogError("Allocate was called without a match id; no server was requested");
				return AllocateError("The allocate request has no match id.");
			}

			var gameKey = allocatorConfig.GameKey?.Trim();
			if (string.IsNullOrEmpty(gameKey) || gameKey == SplatterVaultAllocatorConfig.GameKeyPlaceholder)
			{
				logger.LogError("SplatterVaultAllocatorConfig.GameKey is not set; no server was requested for match {MatchId}", matchId);
				return AllocateError("SplatterVaultAllocatorConfig.GameKey is not set. Set it to your game's key from the SplatterVault game console in ModuleConfig.Setup() (Project/SplatterVaultAllocator.cs).");
			}

			var urlProblem = ApiBaseUrlProblem();
			if (urlProblem != null)
			{
				logger.LogError("{Problem}; no server was requested for match {MatchId}", urlProblem, matchId);
				return AllocateError(urlProblem);
			}

			var secret = await ReadApiKeyAsync(context);
			apiKey = secret.Key;
			if (apiKey == null)
				return AllocateError(secret.Problem!);

			var results = request!.MatchmakingResults;
			var properties = results?.MatchProperties ?? new Dictionary<string, object>();
			var playerIps = ExtractPlayerIps(properties);

			var area = ResolveArea(properties, results?.PoolName);
			if (string.Equals(area, "AUTO", StringComparison.OrdinalIgnoreCase) && playerIps.Count == 0)
			{
				// AUTO without player addresses would place the server near Cloud Code's own datacenter.
				var fallback = allocatorConfig.DefaultArea?.Trim();
				if (string.IsNullOrEmpty(fallback) || string.Equals(fallback, "AUTO", StringComparison.OrdinalIgnoreCase))
				{
					return AllocateError("Region AUTO needs player IPs, and this match has none. Set DefaultArea to an area id (such as us-east) or a region code.");
				}
				logger.LogWarning("Region AUTO needs player IPs and match {MatchId} has none; using DefaultArea {Area}", matchId, fallback);
				area = fallback;
			}
			if (string.IsNullOrEmpty(area))
			{
				return AllocateError("No SplatterVault area or region for this match. Set DefaultArea in ModuleConfig.Setup().");
			}
			if (playerIps.Count == 0 && IsAreaId(area))
			{
				logger.LogWarning("Match {MatchId} has no player IPs, so SplatterVault picks the region inside area {Area} from Cloud Code's own address, not the players'. Send each player's public IP in ticket CustomData (PlayerIpCustomDataKey), or map to region codes", matchId, area);
			}

			var friendlyName = FriendlyNameFor(matchId);
			var body = new CreateCreditSessionRequest
			{
				GameTypeConfigKey = gameKey,
				Region = area,
				FriendlyName = friendlyName,
				PlayerIps = playerIps.Count > 0 ? playerIps : null,
				EnvironmentVariables = BuildLaunchArguments(matchId),
				ServerSizeId = allocatorConfig.ServerSizeId,
				Channel = string.IsNullOrWhiteSpace(allocatorConfig.Channel) ? null : allocatorConfig.Channel,
				IdleTimeoutMinutes = allocatorConfig.IdleTimeoutMinutes,
				AutoDestroyOnProcessExit = allocatorConfig.AutoDestroyOnProcessExit,
			};

			using var http = httpClientFactory.Create(RequestTimeout);
			var client = new SplatterVaultClient(http, allocatorConfig.ApiBaseUrl!.Trim(), apiKey);

			// Matchmaker may call Allocate again for a match whose first answer it never got: take the session an
			// earlier invocation started rather than start a second server. A failed look-up does not stop the create.
			var lookupTime = budget.ForCall(LookupTimeout, MinimumCallTime + RecoveryReserve);
			if (lookupTime != null)
			{
				var before = await FindOpenSessionAsync(client, friendlyName, gameKey, lookupTime.Value);
				if (before.Found is { } existing)
				{
					logger.LogInformation("SplatterVault session {SessionId} already exists for match {MatchId}; using it", existing.Id, matchId);
					return AllocateCreated(existing.Id, area, gameKey);
				}
				if (!before.Listed.IsSuccess)
					logger.LogWarning("Could not check for an existing SplatterVault session of match {MatchId} ({Problem}); starting one", matchId, Describe(before.Listed));
			}

			var createTime = budget.ForCall(RequestTimeout, RecoveryReserve);
			if (createTime == null)
			{
				logger.LogError("No time left in this invocation to start a SplatterVault server for match {MatchId}", matchId);
				return AllocateError("No time was left in this call to ask SplatterVault for a server (reading the secret or the look-up was slow). No server was started.");
			}

			var created = await CreateAsync(client, body, createTime.Value);

			if (created.IsRetryableRefusal)
			{
				var wait = created.RetryAfter ?? DefaultRetryWait;
				if (budget.Left - wait - RecoveryReserve >= MinimumCallTime)
				{
					logger.LogWarning("SplatterVault refused the create for match {MatchId} for now ({Problem}); asking once more in {Seconds} s", matchId, Describe(created), wait.TotalSeconds);
					await Delay(wait, CancellationToken.None);
					var retryTime = budget.ForCall(RequestTimeout, RecoveryReserve);
					if (retryTime != null)
					{
						created = await CreateAsync(client, body, retryTime.Value);
						if (created.IsRetryableRefusal)
						{
							logger.LogError("SplatterVault refused the create for match {MatchId} twice: {Problem}", matchId, Describe(created));
							return AllocateError($"{Describe(created)}. No server was started; SplatterVault refused twice, so try again later.");
						}
					}
				}
				if (created.IsRetryableRefusal)
				{
					logger.LogError("SplatterVault refused the create for match {MatchId} and there was no time to ask again: {Problem}", matchId, Describe(created));
					var after = created.RetryAfter is { } asked ? $" SplatterVault asked to wait {Math.Ceiling(asked.TotalSeconds)} s, longer than this call had left." : "";
					return AllocateError($"{Describe(created)}. No server was started.{after}");
				}
			}

			if (created.IsSuccess && created.Value is { Id: > 0 } session)
			{
				Learn(gameKey, session);
				logger.LogInformation("SplatterVault session {SessionId} created for match {MatchId} in {Area} ({PlayerIpCount} player IPs)", session.Id, matchId, area, playerIps.Count);
				return AllocateCreated(session.Id, area, gameKey);
			}

			if (created.IsSuccess || created.IsOutcomeUnknown)
			{
				// The create may have started a server. Never send it again (that would start a second server):
				// look for the session by its name instead.
				logger.LogWarning("SplatterVault create for match {MatchId} got no usable answer ({Problem}); looking for it by name", matchId, Describe(created));
				return await RecoverAsync(client, matchId, friendlyName, area, gameKey, budget);
			}

			logger.LogError("SplatterVault create for match {MatchId} was refused: {Problem}", matchId, Describe(created));
			return AllocateError(Describe(created));
		}
		catch (Exception e)
		{
			var message = Clean(e.Message, apiKey);
			logger.LogError("SplatterVault allocation for match {MatchId} failed: {ExceptionType}: {Message}", matchId, e.GetType().Name, message);
			return AllocateError($"SplatterVault allocation failed: {message}");
		}
	}

	[CloudCodeFunction("Matchmaker_PollAllocation")]
	public async Task<PollResponse> Poll(IExecutionContext context, PollRequest request)
	{
		var budget = new Budget(Time);
		var matchId = request?.MatchId ?? "";
		string? apiKey = null;
		var sessionId = ReadSessionId(request?.AllocationData);
		if (sessionId == null)
		{
			logger.LogError("Poll for match {MatchId} has no SplatterVault sessionId in AllocationData", matchId);
			return PollError("AllocationData has no SplatterVault sessionId.");
		}

		try
		{
			var urlProblem = ApiBaseUrlProblem();
			if (urlProblem != null)
			{
				logger.LogError("{Problem}; cannot poll SplatterVault session {SessionId}", urlProblem, sessionId);
				return PollError(urlProblem);
			}

			var secret = await ReadApiKeyAsync(context);
			apiKey = secret.Key;
			if (apiKey == null)
				return PollError(secret.Problem!);

			using var http = httpClientFactory.Create(RequestTimeout);
			var client = new SplatterVaultClient(http, allocatorConfig.ApiBaseUrl!.Trim(), apiKey);

			ServerSession? session = null;
			var readTime = budget.ForCall(RequestTimeout);
			if (readTime == null)
			{
				logger.LogWarning("No time left to read SplatterVault session {SessionId} (match {MatchId}); will poll again", sessionId, matchId);
			}
			else
			{
				ApiResult<ServerSession> answer;
				using (var cancel = new CancellationTokenSource(readTime.Value))
				{
					answer = await client.GetSessionAsync(sessionId.Value, cancel.Token);
				}

				if (answer.IsSuccess && answer.Value is { } read)
				{
					session = read;
					var gameKey = allocatorConfig.GameKey?.Trim();
					if (!string.IsNullOrEmpty(gameKey))
						Learn(gameKey, read);

					if (read.IsReadyForPlayers(Time.GetUtcNow(), allocatorConfig.AllowReadyDeadlineFallback, allocatorConfig.RequireSecureUrl))
					{
						var assignment = BuildAssignment(read);
						logger.LogInformation("SplatterVault session {SessionId} is ready for match {MatchId} in {Region}", read.Id, matchId, Clean(read.Region, apiKey));
						return new PollResponse(PollStatus.Allocated) { AssignmentData = assignment };
					}

					if (read.IsEnded)
					{
						var reason = string.IsNullOrEmpty(read.StopReason) ? "" : $" (stop reason: {Clean(read.StopReason, apiKey)})";
						logger.LogError("SplatterVault session {SessionId} for match {MatchId} ended before it was ready{Reason}", read.Id, matchId, reason);
						return PollError($"SplatterVault session {read.Id} ended before it was ready{reason}.");
					}
				}
				else if (!answer.IsSuccess && !answer.IsTransient)
				{
					logger.LogError("Polling SplatterVault session {SessionId} for match {MatchId} was refused: {Problem}", sessionId, matchId, Describe(answer));
					return PollError(Describe(answer));
				}
				else if (!answer.IsSuccess)
				{
					logger.LogWarning("Polling SplatterVault session {SessionId} failed for now ({Problem}); will poll again", sessionId, Describe(answer));
				}
			}

			// Not ready yet, or a passing failure.
			var createdTime = request!.AllocationCreatedTime;
			var giveUpTime = GiveUpTime(createdTime, session);
			if (giveUpTime != null && Time.GetUtcNow() > giveUpTime.Value)
			{
				var outcome = await CleanUpAsync(client, sessionId.Value, session, matchId, budget);
				if (giveUpTime.Value > createdTime + TimeSpan.FromSeconds(allocatorConfig.MaxAllocationSeconds))
				{
					var waited = (long)(Time.GetUtcNow() - createdTime).TotalSeconds;
					return PollError($"SplatterVault session {sessionId} was not ready by its ready deadline (waited {waited} s); {outcome}");
				}
				return PollError($"SplatterVault session {sessionId} was not ready within {allocatorConfig.MaxAllocationSeconds} s; {outcome}");
			}

			return new PollResponse(PollStatus.Pending);
		}
		catch (Exception e)
		{
			var message = Clean(e.Message, apiKey);
			logger.LogError("Polling SplatterVault session {SessionId} for match {MatchId} failed: {ExceptionType}: {Message}", sessionId, matchId, e.GetType().Name, message);
			return PollError($"Polling SplatterVault failed: {message}");
		}
	}

	private async Task<ApiResult<ServerSession>> CreateAsync(SplatterVaultClient client, CreateCreditSessionRequest body, TimeSpan time)
	{
		using var cancel = new CancellationTokenSource(time);
		return await client.CreateCreditSessionAsync(body, cancel.Token);
	}

	private sealed record Lookup(ApiResult<List<ServerSession>> Listed, ServerSession? Found);

	/// <summary>
	/// Lists this key's open sessions (no organizationId: an organization key lists its own sessions, which needs no
	/// permission beyond Create sessions) and takes the newest one with this match's name and this game.
	/// </summary>
	private async Task<Lookup> FindOpenSessionAsync(SplatterVaultClient client, string friendlyName, string gameKey, TimeSpan time)
	{
		ApiResult<List<ServerSession>> listed;
		using (var cancel = new CancellationTokenSource(time))
		{
			listed = await client.ListCreditSessionsAsync(OpenStatuses, cancel.Token);
		}

		// A 2xx whose body could not be read finds nothing.
		var found = !listed.IsSuccess
			? null
			: (listed.Value ?? new List<ServerSession>())
				.Where(s => s.Id > 0 && s.FriendlyName == friendlyName && !s.IsEnded && IsSameGame(gameKey, s))
				.OrderByDescending(s => s.Id)
				.FirstOrDefault();
		return new Lookup(listed, found);
	}

	/// <summary>
	/// After a create whose answer was lost: waits a moment (the create may still be committing), then looks for the
	/// session by its name. A 401/403 means the session cannot be found from here.
	/// </summary>
	private async Task<AllocateResponse> RecoverAsync(SplatterVaultClient client, string matchId, string friendlyName, string area, string gameKey, Budget budget)
	{
		if (budget.Left - RecoveryWait >= MinimumCallTime)
			await Delay(RecoveryWait, CancellationToken.None);

		var time = budget.ForCall(RequestTimeout);
		if (time == null)
		{
			logger.LogError("No time left to look for the SplatterVault session of match {MatchId}", matchId);
			return AllocateError($"SplatterVault did not answer the create in time, and there was no time left to look for session \"{friendlyName}\". If it started, it stops itself after {allocatorConfig.IdleTimeoutMinutes} minutes without players.");
		}

		var lookup = await FindOpenSessionAsync(client, friendlyName, gameKey, time.Value);
		var listed = lookup.Listed;
		if (!listed.IsSuccess)
		{
			var detail = listed.Status is 401 or 403
				? $"this API key may not list sessions ({Describe(listed)})"
				: $"listing sessions failed ({Describe(listed)})";
			logger.LogError("Could not look for the SplatterVault session of match {MatchId}: {Detail}", matchId, detail);
			return AllocateError($"SplatterVault did not answer the create in time and the session could not be looked up: {detail}. If it started, it stops itself after {allocatorConfig.IdleTimeoutMinutes} minutes without players.");
		}

		if (lookup.Found is not { } found)
		{
			logger.LogError("No SplatterVault session named {FriendlyName} after a lost create answer for match {MatchId}", friendlyName, matchId);
			return AllocateError($"SplatterVault did not answer the create in time, and no session named \"{friendlyName}\" was found.");
		}

		logger.LogInformation("Found SplatterVault session {SessionId} for match {MatchId} after a lost create answer", found.Id, matchId);
		return AllocateCreated(found.Id, area, gameKey);
	}

	/// <summary>
	/// Best effort, within what is left of the budget: stops an Active session, deletes one still starting (Pending).
	/// When the status is unknown, tries the stop and, if SplatterVault says the session is not Active, the delete.
	/// Returns how it went, for the error message.
	/// </summary>
	private async Task<string> CleanUpAsync(SplatterVaultClient client, long sessionId, ServerSession? session, string matchId, Budget budget)
	{
		var idle = $"it stops itself after {allocatorConfig.IdleTimeoutMinutes} minutes without players.";
		try
		{
			bool starting = session?.IsStarting == true;
			if (!starting)
			{
				var time = budget.ForCall(RequestTimeout);
				if (time == null)
				{
					logger.LogWarning("No time left to stop SplatterVault session {SessionId} (match {MatchId}); it stops itself after {IdleMinutes} minutes without players", sessionId, matchId, allocatorConfig.IdleTimeoutMinutes);
					return $"there was no time left to stop it, so {idle}";
				}

				ApiResult<bool> stopped;
				using (var cancel = new CancellationTokenSource(time.Value))
				{
					stopped = await client.StopCreditSessionAsync(sessionId, cancel.Token);
				}
				if (stopped.IsSuccess)
				{
					logger.LogWarning("Stopped SplatterVault session {SessionId}: match {MatchId} gave up waiting for it", sessionId, matchId);
					return "it was stopped.";
				}

				// 400: not Active. Only worth a delete when the status was not known to be Active.
				if (!(session == null && stopped.Status == 400))
				{
					logger.LogWarning("Could not stop SplatterVault session {SessionId} (match {MatchId}): {Problem}; it stops itself after {IdleMinutes} minutes without players", sessionId, matchId, Describe(stopped), allocatorConfig.IdleTimeoutMinutes);
					return $"it could not be stopped ({Describe(stopped)}), so {idle}";
				}
			}

			var deleteTime = budget.ForCall(RequestTimeout);
			if (deleteTime == null)
			{
				logger.LogWarning("No time left to delete SplatterVault session {SessionId} (match {MatchId}); it stops itself after {IdleMinutes} minutes without players", sessionId, matchId, allocatorConfig.IdleTimeoutMinutes);
				return $"there was no time left to delete it, so {idle}";
			}

			ApiResult<bool> deleted;
			using (var cancel = new CancellationTokenSource(deleteTime.Value))
			{
				deleted = await client.DeletePendingSessionAsync(sessionId, cancel.Token);
			}
			if (deleted.IsSuccess)
			{
				logger.LogWarning("Deleted SplatterVault session {SessionId} while it was still starting: match {MatchId} gave up waiting for it", sessionId, matchId);
				return "it was deleted while still starting.";
			}
			logger.LogWarning("Could not delete SplatterVault session {SessionId} (match {MatchId}): {Problem}; it stops itself after {IdleMinutes} minutes without players", sessionId, matchId, Describe(deleted), allocatorConfig.IdleTimeoutMinutes);
			return $"it could not be deleted ({Describe(deleted)}), so {idle}";
		}
		catch (Exception e)
		{
			logger.LogWarning("Could not clean up SplatterVault session {SessionId} (match {MatchId}): {ExceptionType}", sessionId, matchId, e.GetType().Name);
			return $"it could not be stopped, so {idle}";
		}
	}

	/// <summary>Reads the API key, giving the Secret Manager at most <see cref="SecretTimeout"/>.</summary>
	private async Task<(string? Key, string? Problem)> ReadApiKeyAsync(IExecutionContext context)
	{
		var missing = $"Could not read the secret {ApiKeySecretName}. Add your SplatterVault organization API key under Administration > Secrets in the Unity Dashboard.";
		try
		{
			var fetch = gameApiClient.SecretManager.GetSecret(context, ApiKeySecretName);
			if (!fetch.IsCompleted)
			{
				using var stopWaiting = new CancellationTokenSource();
				var first = await Task.WhenAny(fetch, Delay(SecretTimeout, stopWaiting.Token));
				if (first != fetch)
				{
					// Observe a late failure so it is never reported as unobserved.
					_ = fetch.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
					logger.LogError("Reading the secret {SecretName} took longer than {Seconds} s", ApiKeySecretName, SecretTimeout.TotalSeconds);
					return (null, $"Reading the secret {ApiKeySecretName} took longer than {SecretTimeout.TotalSeconds} s. Try again.");
				}
				stopWaiting.Cancel();
			}

			Secret secret = await fetch;
			var value = secret?.Value?.Trim();
			if (string.IsNullOrEmpty(value))
			{
				logger.LogError("The secret {SecretName} is empty", ApiKeySecretName);
				return (null, missing);
			}
			return (value, null);
		}
		catch (Exception e)
		{
			// The exception never carries the secret's value, but only its type is logged.
			logger.LogError("Could not read the secret {SecretName}: {ExceptionType}", ApiKeySecretName, e.GetType().Name);
			return (null, missing);
		}
	}

	/// <summary>Null when <see cref="SplatterVaultAllocatorConfig.ApiBaseUrl"/> is safe to send the key to, else why not.</summary>
	private string? ApiBaseUrlProblem()
	{
		var text = allocatorConfig.ApiBaseUrl?.Trim();
		if (string.IsNullOrEmpty(text) || !Uri.TryCreate(text, UriKind.Absolute, out var uri))
			return "SplatterVaultAllocatorConfig.ApiBaseUrl is not an absolute URL. Leave it at https://splattervault.com/rest.";
		if (uri.Scheme == Uri.UriSchemeHttps)
			return null;
		if (uri.Scheme == Uri.UriSchemeHttp && uri.Host is "localhost" or "127.0.0.1")
			return null;
		return $"SplatterVaultAllocatorConfig.ApiBaseUrl must use https (it is {uri.Scheme}://{uri.Host}): the API key is sent with every request. http is allowed only for localhost and 127.0.0.1.";
	}

	/// <summary>
	/// The assignment for a ready session: the IP address and port players connect to, and in customData the session
	/// id, the host name, and the url, code, password and named ports when the session has them.
	/// </summary>
	private AssignmentData BuildAssignment(ServerSession session)
	{
		var connection = session.Connection!;
		var host = connection.Host!.Trim();
		var address = host;
		if (allocatorConfig.PreferIpAddress && !ServerSession.IsIpLiteral(host) && ServerSession.IsIpLiteral(session.SlaveIp))
			address = session.SlaveIp!.Trim();

		var customData = new Dictionary<string, object>
		{
			{ "sessionId", session.Id },
			{ "host", host },
		};
		if (!string.IsNullOrEmpty(connection.Url))
			customData["url"] = connection.Url!;
		if (!string.IsNullOrEmpty(connection.Code))
			customData["code"] = connection.Code!;
		if (!string.IsNullOrEmpty(connection.Password))
			customData["password"] = connection.Password!;
		foreach (var port in connection.Ports ?? new List<SessionPort>())
		{
			if (port != null && !string.IsNullOrWhiteSpace(port.Id) && port.Port is > 0)
				customData[$"port_{port.Id.Trim()}"] = port.Port.Value;
		}

		return AssignmentData.IpPort(address, connection.PrimaryPort!.Value, customData);
	}

	/// <summary>
	/// Resolves where to start the server, in priority order:
	/// 1. <c>MatchProperties["Region"]</c> → <see cref="SplatterVaultAllocatorConfig.AreaByRegion"/> (Unity QoS picked it)
	/// 2. <c>PoolName</c> → <see cref="SplatterVaultAllocatorConfig.AreaByPool"/> (one pool per region)
	/// 3. <see cref="SplatterVaultAllocatorConfig.DefaultArea"/>
	/// Both maps are matched ignoring case, whatever dictionary the studio set.
	/// </summary>
	private string ResolveArea(Dictionary<string, object> properties, string? poolName)
	{
		var region = AsString(GetMember(properties, "Region"))?.Trim();
		if (!string.IsNullOrEmpty(region))
		{
			if (TryLookup(allocatorConfig.AreaByRegion, region, out var regionArea))
			{
				logger.LogInformation("Area resolved via QoS: MatchProperties[Region]={Region} → {Area}", region, regionArea);
				return regionArea;
			}
			logger.LogWarning("MatchProperties[Region]={Region} has no entry in AreaByRegion; falling through", region);
		}

		var pool = poolName?.Trim();
		if (!string.IsNullOrEmpty(pool) && TryLookup(allocatorConfig.AreaByPool, pool, out var poolArea))
		{
			logger.LogInformation("Area resolved via pool: PoolName={Pool} → {Area}", pool, poolArea);
			return poolArea;
		}

		return allocatorConfig.DefaultArea?.Trim() ?? "";
	}

	private static bool TryLookup(Dictionary<string, string>? map, string key, out string value)
	{
		value = "";
		if (map == null)
			return false;
		if (map.TryGetValue(key, out var exact) && !string.IsNullOrWhiteSpace(exact))
		{
			value = exact.Trim();
			return true;
		}
		foreach (var pair in map)
		{
			if (string.Equals(pair.Key?.Trim(), key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pair.Value))
			{
				value = pair.Value.Trim();
				return true;
			}
		}
		return false;
	}

	private static bool IsAreaId(string area) =>
		KnownAreaIds.Contains(area) || (area.Contains('-') && !string.Equals(area, "AUTO", StringComparison.OrdinalIgnoreCase));

	/// <summary>
	/// Up to 32 valid player IP addresses from <c>MatchProperties["Players"][].CustomData[PlayerIpCustomDataKey]</c>.
	/// Repeats are kept: SplatterVault counts each as one more player at that address. Reads Newtonsoft tokens (what
	/// Matchmaker sends), System.Text.Json elements and plain .NET lists and dictionaries alike. Addresses are never logged.
	/// </summary>
	private List<string> ExtractPlayerIps(Dictionary<string, object> properties)
	{
		var result = new List<string>();
		var key = allocatorConfig.PlayerIpCustomDataKey;
		if (string.IsNullOrEmpty(key))
			return result;

		var players = GetMember(properties, "Players");
		if (players == null)
		{
			logger.LogDebug("No Players in MatchProperties");
			return result;
		}

		int skipped = 0;
		foreach (var player in EnumerateItems(players))
		{
			var ip = AsString(GetMember(GetMember(player, "CustomData"), key))?.Trim();
			if (string.IsNullOrEmpty(ip))
				continue;
			if (ServerSession.IsIpLiteral(ip) && IPAddress.TryParse(ip, out var parsed))
			{
				result.Add(parsed.ToString());
				if (result.Count == SplatterVaultAllocatorConfig.MaxPlayerIps)
					break;
			}
			else
			{
				skipped++;
			}
		}

		if (skipped > 0)
			logger.LogDebug("Ignored {Count} player IP values that are not IP addresses", skipped);
		if (result.Count == 0)
			logger.LogDebug("No player IPs in CustomData[{Key}]", key);
		return result;
	}

	private Dictionary<string, string>? BuildLaunchArguments(string matchId)
	{
		var args = new Dictionary<string, string>();
		foreach (var (flag, value) in allocatorConfig.ExtraArguments ?? new Dictionary<string, string>())
		{
			if (!string.IsNullOrWhiteSpace(flag))
				args[flag] = value ?? "";
		}
		if (!string.IsNullOrWhiteSpace(allocatorConfig.MatchIdArgument))
			args[allocatorConfig.MatchIdArgument!.Trim()] = matchId;
		return args.Count > 0 ? args : null;
	}

	private string FriendlyNameFor(string matchId)
	{
		var name = (allocatorConfig.FriendlyNamePrefix ?? "") + matchId;
		return name.Length <= SplatterVaultAllocatorConfig.MaxFriendlyNameLength
			? name
			: name.Substring(0, SplatterVaultAllocatorConfig.MaxFriendlyNameLength);
	}

	/// <summary>
	/// When Poll gives up on a session that is not ready, or null for never (<c>MaxAllocationSeconds</c> 0 or less, or no
	/// creation time). Normally the allocation's creation plus <c>MaxAllocationSeconds</c>. With the ready deadline fallback,
	/// a session that reports its <c>readyDeadlineAt</c> is waited for until <see cref="ReadyDeadlineMargin"/> past it, even
	/// past <c>MaxAllocationSeconds</c> (at most <see cref="MaxReadyDeadlineWait"/> more): SplatterVault sets the deadline
	/// when the server is up (plus 300 s, more for browser games), so with the default 300 s it always falls after Poll
	/// would give up and the fallback could otherwise never apply. A session that could not be read this time is given
	/// until that same limit; the next read decides.
	/// </summary>
	private DateTimeOffset? GiveUpTime(DateTimeOffset allocationCreatedTime, ServerSession? session)
	{
		if (allocatorConfig.MaxAllocationSeconds <= 0 || allocationCreatedTime == default)
			return null;
		var giveUp = allocationCreatedTime + TimeSpan.FromSeconds(allocatorConfig.MaxAllocationSeconds);
		if (!allocatorConfig.AllowReadyDeadlineFallback)
			return giveUp;

		var limit = giveUp + MaxReadyDeadlineWait;
		DateTimeOffset wanted;
		if (session == null)
			wanted = limit;
		else if (session.ReadyDeadlineAt is { } readyDeadline && !session.IsEnded)
			wanted = readyDeadline + ReadyDeadlineMargin;
		else
			return giveUp;

		if (wanted > limit)
			wanted = limit;
		return wanted > giveUp ? wanted : giveUp;
	}

	private TimeSpan RequestTimeout =>
		TimeSpan.FromSeconds(Math.Clamp(allocatorConfig.RequestTimeoutSeconds, 1, (int)InvocationBudget.TotalSeconds));

	private static void Learn(string gameKey, ServerSession session)
	{
		if (session.GameTypeConfigId is > 0 || !string.IsNullOrEmpty(session.GameType))
			KnownGames[gameKey] = new GameIdentity(session.GameTypeConfigId is > 0 ? session.GameTypeConfigId : null, session.GameType);
	}

	/// <summary>
	/// Whether a listed session is of this module's game. Until the game's id is known (no session created or polled yet
	/// in this process), the name alone decides: it carries the Unity match id.
	/// </summary>
	private static bool IsSameGame(string gameKey, ServerSession session)
	{
		if (!KnownGames.TryGetValue(gameKey, out var game))
			return true;
		if (game.Id is > 0 && session.GameTypeConfigId is > 0)
			return game.Id == session.GameTypeConfigId;
		if (!string.IsNullOrEmpty(game.Name) && !string.IsNullOrEmpty(session.GameType))
			return game.Name == session.GameType;
		return true;
	}

	/// <summary>The invocation's time budget, measured on <see cref="Time"/>.</summary>
	private sealed class Budget(TimeProvider time)
	{
		private readonly long _start = time.GetTimestamp();

		public TimeSpan Left => InvocationBudget - time.GetElapsedTime(_start);

		/// <summary>How long the next call may take: at most <paramref name="cap"/>, keeping <paramref name="reserve"/> for what comes after. Null when that is under a second.</summary>
		public TimeSpan? ForCall(TimeSpan cap, TimeSpan reserve = default)
		{
			var available = Left - reserve;
			var time = available < cap ? available : cap;
			return time >= MinimumCallTime ? time : null;
		}
	}

	private static string Describe<T>(ApiResult<T> result) => result.Outcome switch
	{
		ApiOutcome.NoAnswer => $"SplatterVault: {result.ErrorMessage ?? "no answer"}",
		ApiOutcome.Ok => $"SplatterVault {result.Status}: the answer could not be read",
		_ => $"SplatterVault {result.Status}: {result.ErrorMessage}",
	};

	/// <summary>Text from outside (an exception, an API field) made safe for a message or a log: the key is taken out first, then the text is cut.</summary>
	private static string Clean(string? text, string? secret)
	{
		if (string.IsNullOrEmpty(text))
			return "";
		var safe = string.IsNullOrEmpty(secret) ? text : text.Replace(secret, "[redacted]", StringComparison.Ordinal);
		safe = safe.Replace('\r', ' ').Replace('\n', ' ');
		return safe.Length <= MaxTextLength ? safe : safe.Substring(0, MaxTextLength) + "...";
	}

	private static AllocateResponse AllocateCreated(long sessionId, string area, string gameKey) =>
		new(AllocateStatus.Created)
		{
			AllocationData = new Dictionary<string, object>
			{
				{ "sessionId", sessionId },
				{ "region", area },
				{ "gameKey", gameKey },
			},
		};

	private static AllocateResponse AllocateError(string message) =>
		new(AllocateStatus.Error) { Message = message };

	private static PollResponse PollError(string message) =>
		new(PollStatus.Error) { Message = message };

	// ── Defensive readers for MatchProperties and AllocationData ──────
	// Matchmaker hands these over as Newtonsoft tokens (JObject/JArray/JValue); other callers may pass
	// System.Text.Json elements, plain dictionaries, lists, strings and numbers. Every reader accepts all of them.

	internal static long? ReadSessionId(Dictionary<string, object>? data)
	{
		if (data == null || !data.TryGetValue("sessionId", out var raw) || raw == null)
			return null;
		var value = raw switch
		{
			JValue token => token.Value,
			JsonElement { ValueKind: JsonValueKind.Number } number => number.TryGetInt64(out var whole) ? whole : number.GetDouble(),
			JsonElement { ValueKind: JsonValueKind.String } text => text.GetString(),
			JsonElement => null,
			_ => raw,
		};
		try
		{
			long id = value switch
			{
				bool => 0,
				long l => l,
				int i => i,
				double d => d == Math.Floor(d) && d is >= 1 and <= long.MaxValue ? (long)d : 0,
				string s => long.Parse(s.Trim(), System.Globalization.CultureInfo.InvariantCulture),
				IConvertible c => Convert.ToInt64(c, System.Globalization.CultureInfo.InvariantCulture),
				_ => 0,
			};
			return id > 0 ? id : null;
		}
		catch (Exception e) when (e is FormatException or OverflowException or InvalidCastException)
		{
			return null;
		}
	}

	private static object? GetMember(object? container, string name)
	{
		switch (container)
		{
			case null:
				return null;
			case JObject json:
				return json.GetValue(name, StringComparison.OrdinalIgnoreCase);
			case JValue { Type: JTokenType.String } text:
				return GetMember(ParseObject(text.Value<string>()), name);
			case JToken:
				return null;
			case JsonElement { ValueKind: JsonValueKind.Object } element:
				foreach (var property in element.EnumerateObject())
				{
					if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
						return property.Value;
				}
				return null;
			case JsonElement { ValueKind: JsonValueKind.String } element:
				return GetMember(ParseObject(element.GetString()), name);
			case JsonElement:
				return null;
			case string text:
				return GetMember(ParseObject(text), name);
			case IDictionary<string, object> dictionary:
				if (dictionary.TryGetValue(name, out var exact))
					return exact;
				foreach (var pair in dictionary)
				{
					if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
						return pair.Value;
				}
				return null;
			case IDictionary dictionary:
				foreach (DictionaryEntry entry in dictionary)
				{
					if (entry.Key is string key && string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
						return entry.Value;
				}
				return null;
		}

		var type = container.GetType();
		if (type.IsPrimitive || container is IEnumerable)
			return null;
		// A typed model, such as Unity.Services.Matchmaker.Model.Player (Id, CustomData).
		var property2 = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
		return property2?.GetIndexParameters().Length == 0 ? property2.GetValue(container) : null;
	}

	private static IEnumerable<object?> EnumerateItems(object? list)
	{
		switch (list)
		{
			case JArray array:
				return array;
			case JValue { Type: JTokenType.String } text:
				return EnumerateItems(ParseArray(text.Value<string>()));
			case JsonElement { ValueKind: JsonValueKind.Array } element:
				return element.EnumerateArray().Select(item => (object?)item).ToList();
			case JsonElement { ValueKind: JsonValueKind.String } element:
				return EnumerateItems(ParseArray(element.GetString()));
			case JsonElement:
				return Array.Empty<object?>();
			case string text:
				return EnumerateItems(ParseArray(text));
			case JToken:
			case IDictionary:
			case IDictionary<string, object>:
				return Array.Empty<object?>();
			case IEnumerable items:
				return items.Cast<object?>();
			default:
				return Array.Empty<object?>();
		}
	}

	private static string? AsString(object? value) => value switch
	{
		null => null,
		JValue { Type: JTokenType.String } token => token.Value<string>(),
		JToken => null,
		JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
		JsonElement => null,
		string text => text,
		_ => null,
	};

	private static JObject? ParseObject(string? text)
	{
		if (string.IsNullOrWhiteSpace(text) || text.TrimStart()[0] != '{')
			return null;
		try { return JObject.Parse(text); }
		catch (JsonException) { return null; }
	}

	private static JArray? ParseArray(string? text)
	{
		if (string.IsNullOrWhiteSpace(text) || text.TrimStart()[0] != '[')
			return null;
		try { return JArray.Parse(text); }
		catch (JsonException) { return null; }
	}
}
