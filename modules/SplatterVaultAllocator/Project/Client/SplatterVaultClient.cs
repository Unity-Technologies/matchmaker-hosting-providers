using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SplatterVaultAllocatorModule.Client.Models;

namespace SplatterVaultAllocatorModule.Client;

public interface ISplatterVaultHttpClientFactory
{
	/// <summary>An HttpClient with the given timeout. The API key is added per request, never to the client.</summary>
	HttpClient Create(TimeSpan timeout);
}

public class SplatterVaultHttpClientFactory : ISplatterVaultHttpClientFactory
{
	// Static so the connection pool outlives a single invocation; a per-call handler re-handshakes every request.
	private static readonly SocketsHttpHandler SharedHandler = new()
	{
		PooledConnectionLifetime = TimeSpan.FromMinutes(5),
		PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
		MaxConnectionsPerServer = 300,
		// Never follow a redirect: the API key must only ever go to the configured API.
		AllowAutoRedirect = false,
	};

	public HttpClient Create(TimeSpan timeout)
	{
		// Cloud Code cancels an invocation at 15s; fail with budget left to return an error.
		return new HttpClient(SharedHandler, disposeHandler: false)
		{
			Timeout = timeout,
		};
	}
}

/// <summary>How a SplatterVault request ended.</summary>
public enum ApiOutcome
{
	/// <summary>A 2xx answer.</summary>
	Ok,

	/// <summary>A non-2xx answer; see <see cref="ApiResult{T}.Status"/> and <see cref="ApiResult{T}.ErrorMessage"/>.</summary>
	HttpError,

	/// <summary>No answer: a timeout or a network failure. A create may or may not have happened.</summary>
	NoAnswer,
}

/// <summary>The result of one SplatterVault request. Never carries the API key.</summary>
public sealed class ApiResult<T>
{
	public ApiOutcome Outcome { get; init; }

	/// <summary>The HTTP status, or 0 when there was no answer.</summary>
	public int Status { get; init; }

	/// <summary>The parsed answer of a 2xx; null when the body could not be read.</summary>
	public T? Value { get; init; }

	/// <summary>The API's message for a refusal, or what went wrong when there was no answer.</summary>
	public string? ErrorMessage { get; init; }

	/// <summary>The API's stable error code, when it sent one (such as <c>api_key_rate_limit</c>).</summary>
	public string? ErrorCode { get; init; }

	/// <summary>How long the API asked the caller to wait (the <c>Retry-After</c> header), when it said.</summary>
	public TimeSpan? RetryAfter { get; init; }

	public bool IsSuccess => Outcome == ApiOutcome.Ok;

	/// <summary>
	/// Worth asking again later: no answer, 408, 429 or any 5xx.
	/// </summary>
	public bool IsTransient => Outcome == ApiOutcome.NoAnswer
		|| (Outcome == ApiOutcome.HttpError && (Status == 408 || Status == 429 || Status >= 500));

	/// <summary>
	/// A refusal that carried nothing out and may pass: 408, 429 or 503. A create refused this way can be sent once more.
	/// </summary>
	public bool IsRetryableRefusal => Outcome == ApiOutcome.HttpError && (Status == 408 || Status == 429 || Status == 503);

	/// <summary>
	/// A write whose outcome is unknown: no answer, 500, 502 or 504 (the request may have been carried out).
	/// </summary>
	public bool IsOutcomeUnknown => Outcome == ApiOutcome.NoAnswer
		|| (Outcome == ApiOutcome.HttpError && (Status == 500 || Status == 502 || Status == 504));
}

/// <summary>
/// The SplatterVault calls the allocator makes, with an organization API key in the <c>X-API-Key</c> header.
/// </summary>
public sealed class SplatterVaultClient
{
	private const string ApiKeyHeader = "X-API-Key";
	private const int MaxMessageLength = 300;

	private static readonly JsonSerializerSettings ReadSettings = new()
	{
		DateParseHandling = DateParseHandling.DateTimeOffset,
	};

	private static readonly JsonSerializerSettings WriteSettings = new()
	{
		NullValueHandling = NullValueHandling.Ignore,
	};

	private readonly HttpClient _http;
	private readonly string _baseUrl;
	private readonly string _apiKey;

	public SplatterVaultClient(HttpClient http, string baseUrl, string apiKey)
	{
		_http = http ?? throw new ArgumentNullException(nameof(http));
		_baseUrl = (baseUrl ?? throw new ArgumentNullException(nameof(baseUrl))).TrimEnd('/');
		_apiKey = apiKey ?? throw new ArgumentNullException(nameof(apiKey));
	}

	/// <summary><c>POST /credits/sessions</c>: 201 with the new session.</summary>
	public async Task<ApiResult<ServerSession>> CreateCreditSessionAsync(CreateCreditSessionRequest body, CancellationToken cancellationToken)
	{
		var content = new StringContent(JsonConvert.SerializeObject(body, WriteSettings), Encoding.UTF8, "application/json");
		var raw = await SendAsync(HttpMethod.Post, "/credits/sessions", content, cancellationToken);
		return Map(raw, token => ReadSession(token));
	}

	/// <summary>
	/// <c>GET /credits/sessions?status=...</c>: this key's credit sessions. No <c>organizationId</c> is sent: an
	/// organization key then lists its own organization, which needs no permission beyond creating sessions.
	/// </summary>
	public async Task<ApiResult<List<ServerSession>>> ListCreditSessionsAsync(string? status, CancellationToken cancellationToken)
	{
		var path = "/credits/sessions" + (string.IsNullOrEmpty(status) ? "" : "?status=" + Uri.EscapeDataString(status));
		var raw = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
		return Map(raw, token =>
		{
			if (token is not JArray array)
				return null;
			var sessions = new List<ServerSession>();
			foreach (var item in array)
			{
				// One unreadable row must not hide the others.
				try
				{
					var session = ReadSession(item);
					if (session != null)
						sessions.Add(session);
				}
				catch (Exception e) when (IsUnreadable(e))
				{
					// Skipped.
				}
			}
			return sessions;
		});
	}

	/// <summary><c>GET /game-sessions/{id}?slim=true</c>.</summary>
	public async Task<ApiResult<ServerSession>> GetSessionAsync(long sessionId, CancellationToken cancellationToken)
	{
		var raw = await SendAsync(HttpMethod.Get, $"/game-sessions/{sessionId}?slim=true", null, cancellationToken);
		return Map(raw, token => ReadSession(token));
	}

	/// <summary><c>POST /credits/sessions/{id}/stop</c>: only an Active session can be stopped (400 otherwise).</summary>
	public async Task<ApiResult<bool>> StopCreditSessionAsync(long sessionId, CancellationToken cancellationToken)
	{
		var raw = await SendAsync(HttpMethod.Post, $"/credits/sessions/{sessionId}/stop", null, cancellationToken);
		return Map(raw, _ => true);
	}

	/// <summary>
	/// <c>DELETE /subscriptions/sessions/{id}</c>: removes a session that is still Pending (any server type, credit sessions
	/// included) and destroys its server. Needs Stop own sessions for a session this key created; 400 once it is Active.
	/// </summary>
	public async Task<ApiResult<bool>> DeletePendingSessionAsync(long sessionId, CancellationToken cancellationToken)
	{
		var raw = await SendAsync(HttpMethod.Delete, $"/subscriptions/sessions/{sessionId}", null, cancellationToken);
		return Map(raw, _ => true);
	}

	private sealed record RawAnswer(ApiOutcome Outcome, int Status, string Body, string? ReasonPhrase, string? Problem, TimeSpan? RetryAfter = null);

	private async Task<RawAnswer> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
	{
		using var request = new HttpRequestMessage(method, _baseUrl + path);
		request.Headers.TryAddWithoutValidation(ApiKeyHeader, _apiKey);
		request.Headers.TryAddWithoutValidation("Accept", "application/json");
		if (content != null)
			request.Content = content;
		else if (method == HttpMethod.Post)
			request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

		try
		{
			using var response = await _http.SendAsync(request, cancellationToken);
			string body = response.Content == null ? "" : await response.Content.ReadAsStringAsync(cancellationToken);
			var outcome = response.IsSuccessStatusCode ? ApiOutcome.Ok : ApiOutcome.HttpError;
			return new RawAnswer(outcome, (int)response.StatusCode, body, response.ReasonPhrase, null, ReadRetryAfter(response));
		}
		catch (OperationCanceledException)
		{
			// HttpClient.Timeout and the invocation budget both end up here.
			return new RawAnswer(ApiOutcome.NoAnswer, 0, "", null, "no answer from SplatterVault in time");
		}
		catch (HttpRequestException)
		{
			return new RawAnswer(ApiOutcome.NoAnswer, 0, "", null, "could not reach SplatterVault");
		}
	}

	private ApiResult<T> Map<T>(RawAnswer raw, Func<JToken, T?> read)
	{
		switch (raw.Outcome)
		{
			case ApiOutcome.NoAnswer:
				return new ApiResult<T> { Outcome = ApiOutcome.NoAnswer, ErrorMessage = raw.Problem };
			case ApiOutcome.Ok:
				T? value = default;
				var token = Parse(raw.Body);
				if (token != null)
				{
					try { value = read(token); }
					catch (Exception e) when (IsUnreadable(e)) { value = default; }
				}
				return new ApiResult<T> { Outcome = ApiOutcome.Ok, Status = raw.Status, Value = value };
			default:
				var (message, code) = ReadError(raw);
				return new ApiResult<T>
				{
					Outcome = ApiOutcome.HttpError,
					Status = raw.Status,
					// The key is taken out of the whole text BEFORE it is cut, so no part of it survives at the cut.
					ErrorMessage = Shorten(Redact(message)),
					ErrorCode = code == null ? null : Shorten(Redact(code)),
					RetryAfter = raw.RetryAfter,
				};
		}
	}

	private static ServerSession? ReadSession(JToken token)
	{
		if (token is not JObject fields)
			return null;
		var session = fields.ToObject<ServerSession>(JsonSerializer.Create(ReadSettings));
		if (session != null)
			session.HasReadyField = fields.ContainsKey("ready");
		return session;
	}

	private static JToken? Parse(string body)
	{
		if (string.IsNullOrWhiteSpace(body))
			return null;
		try
		{
			return JsonConvert.DeserializeObject<JToken>(body, ReadSettings);
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static (string Message, string? Code) ReadError(RawAnswer raw)
	{
		if (Parse(raw.Body) is JObject json)
		{
			try
			{
				var error = json.ToObject<PlatformError>();
				var text = !string.IsNullOrWhiteSpace(error?.Message) ? error!.Message : error?.Error;
				if (!string.IsNullOrWhiteSpace(text))
					return (text!, error?.Code);
			}
			catch (Exception e) when (IsUnreadable(e))
			{
				// Not a PlatformError; fall through to the raw text.
			}
		}

		if (!string.IsNullOrWhiteSpace(raw.Body) && raw.Body.TrimStart()[0] != '<')
			return (raw.Body, null);
		return (string.IsNullOrEmpty(raw.ReasonPhrase) ? $"HTTP {raw.Status}" : raw.ReasonPhrase!, null);
	}

	private static bool IsUnreadable(Exception e) =>
		e is JsonException or FormatException or InvalidCastException or ArgumentException or OverflowException;

	private static TimeSpan? ReadRetryAfter(HttpResponseMessage response)
	{
		var header = response.Headers.RetryAfter;
		if (header?.Delta is { } delta)
			return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
		if (header?.Date is { } date)
		{
			var wait = date - (response.Headers.Date ?? DateTimeOffset.UtcNow);
			return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
		}
		return null;
	}

	private static string Shorten(string text)
	{
		var oneLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
		return oneLine.Length <= MaxMessageLength ? oneLine : oneLine.Substring(0, MaxMessageLength) + "...";
	}

	/// <summary>
	/// Removes the API key from text that came back from the network, in case anything ever echoes it. Always applied to
	/// the whole text before <see cref="Shorten"/> cuts it.
	/// </summary>
	private string Redact(string text) =>
		_apiKey.Length == 0 ? text : text.Replace(_apiKey, "[redacted]", StringComparison.Ordinal);
}
