using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SplatterVaultAllocatorModule;
using SplatterVaultAllocatorModule.Client;
using Unity.Services.CloudCode.Apis;
using Unity.Services.CloudCode.Apis.Matchmaker;
using Unity.Services.CloudCode.Core;
using MatchmakingResults = Unity.Services.CloudCode.Apis.Matchmaker.MatchmakingResults;

namespace SplatterVaultAllocatorTests;

/// <summary>
/// Unit tests of the SplatterVault allocator. Every HTTP request goes to <see cref="FakeHandler"/>: nothing reaches a
/// network. Time runs on <see cref="FakeClock"/>, and every wait of the allocator only moves that clock.
/// </summary>
public class SplatterVaultAllocatorTests
{
	private const string ApiKey = "sv_org_TESTSECRET_never_log_7f3a9c";
	private const string GameKey = "org_TestGame_1763164800000_abcd0001";
	private const string BaseUrl = "https://api.example.test/rest";
	private const string ListPath = "/rest/credits/sessions";
	private const string CreatePath = "/rest/credits/sessions";

	private readonly Mock<ISplatterVaultHttpClientFactory> _httpClientFactoryMock = new();
	private readonly Mock<ISecretClient> _secretClientMock = new();
	private readonly Mock<IGameApiClient> _gameClientMock = new();
	private readonly Mock<IExecutionContext> _executionContextMock = new();
	private FakeLogger<SplatterVaultAllocator> _logger = new();
	private FakeHandler _handler = new();
	private FakeClock _clock = new();
	private List<TimeSpan> _delays = new();

	[SetUp]
	public void SetUp()
	{
		SplatterVaultAllocator.ForgetKnownGames();
		_handler = new FakeHandler();
		_logger = new FakeLogger<SplatterVaultAllocator>();
		_clock = new FakeClock();
		_delays = new List<TimeSpan>();
		_gameClientMock.Reset();
		_secretClientMock.Reset();
		_httpClientFactoryMock.Reset();
		_gameClientMock.SetupGet(g => g.SecretManager).Returns(_secretClientMock.Object);
		_secretClientMock.Setup(s => s.GetSecret(_executionContextMock.Object, It.IsAny<string>()))
			.ReturnsAsync(new Secret(ApiKey));
		_httpClientFactoryMock.Setup(f => f.Create(It.IsAny<TimeSpan>()))
			.Returns(() => new HttpClient(_handler, disposeHandler: false));
		// No open session for the match unless a test says otherwise.
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.OK, "[]");
	}

	[TearDown]
	public void TearDown() => _handler.Dispose();

	private static SplatterVaultAllocatorConfig Config(Action<SplatterVaultAllocatorConfig>? edit = null)
	{
		var config = new SplatterVaultAllocatorConfig
		{
			ApiBaseUrl = BaseUrl,
			GameKey = GameKey,
			DefaultArea = "us-east",
		};
		edit?.Invoke(config);
		return config;
	}

	private SplatterVaultAllocator CreateAllocator(SplatterVaultAllocatorConfig? config = null) =>
		new(_gameClientMock.Object, _httpClientFactoryMock.Object, config ?? Config(), _logger)
		{
			Time = _clock,
			Delay = (wait, _) =>
			{
				_delays.Add(wait);
				_clock.Advance(wait);
				return Task.CompletedTask;
			},
		};

	private static AllocateRequest MakeAllocateRequest(
		string matchId = "match-1234",
		string? poolName = "poolName",
		Dictionary<string, object>? matchProperties = null) =>
		new(matchId, new MatchmakingResults(null, matchId, "poolId", poolName!, "queueName",
			matchProperties ?? new Dictionary<string, object>()));

	private PollRequest MakePollRequest(object sessionId, DateTimeOffset? createdAt = null) =>
		new("match-1234", new Dictionary<string, object> { { "sessionId", sessionId }, { "region", "us-east" }, { "gameKey", GameKey } },
			createdAt ?? _clock.GetUtcNow());

	private static string SessionJson(long id = 981, string status = "Pending", string? friendlyName = "mm-match-1234",
		bool? ready = false, bool includeReady = true, DateTimeOffset? readyDeadlineAt = null, string? stopReason = null,
		string? host = null, int? port = null, string? url = null, string? code = null, string? password = null,
		JArray? ports = null, string? slaveIp = null, long? gameId = 62)
	{
		var session = new JObject
		{
			["id"] = id,
			["status"] = status,
			["friendlyName"] = friendlyName,
			["gameType"] = gameId == null ? null : $"TestGame{gameId}",
			["gameTypeConfigId"] = gameId,
			["region"] = "NYC3",
			["slaveIp"] = slaveIp,
			["stopReason"] = stopReason,
			["readyDeadlineAt"] = readyDeadlineAt?.ToString("o"),
		};
		if (includeReady)
			session["ready"] = ready;
		if (host != null || port != null)
		{
			var connection = new JObject { ["host"] = host, ["primaryPort"] = port };
			if (url != null) connection["url"] = url;
			if (code != null) connection["code"] = code;
			if (password != null) connection["password"] = password;
			if (ports != null) connection["ports"] = ports;
			session["connection"] = connection;
		}
		else
		{
			session["connection"] = null;
		}
		return session.ToString();
	}

	private static string ListJson(params string[] sessions) => "[" + string.Join(",", sessions) + "]";

	private static Dictionary<string, object> PlayersFromJson(string json) =>
		new() { { "Players", JArray.Parse(json) } };

	private JObject CreateBody()
	{
		var create = _handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == CreatePath);
		return JObject.Parse(create.Body!);
	}

	private int Count(HttpMethod method, string path) => _handler.Requests.Count(r => r.Method == method && r.Path == path);

	private IEnumerable<string> AllLogText() =>
		_logger.Collector.GetSnapshot().Select(r => r.Message + " " + r.Exception);

	// ── Allocate: request shape ───────────────────────────────────────

	[Test]
	public async Task AllocatePostsCreateWithKeyHeaderAndBody()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Created), allocation.Message);
		Assert.That(allocation.AllocationData!["sessionId"], Is.EqualTo(981L));
		Assert.That(allocation.AllocationData!["region"], Is.EqualTo("us-east"));
		Assert.That(allocation.AllocationData!["gameKey"], Is.EqualTo(GameKey));

		_secretClientMock.Verify(s => s.GetSecret(_executionContextMock.Object, "SPLATTERVAULT_API_KEY"), Times.Once);

		Assert.That(_handler.Requests.Select(r => r.Method), Is.EqualTo(new[] { HttpMethod.Get, HttpMethod.Post }),
			"one look-up for an existing session, then one create");
		var request = _handler.Requests.Single(r => r.Method == HttpMethod.Post);
		Assert.That(request.Url, Is.EqualTo(BaseUrl + "/credits/sessions"));
		Assert.That(request.ApiKey, Is.EqualTo(ApiKey));
		Assert.That(request.HasAuthorization, Is.False);
		Assert.That(request.ContentType, Is.EqualTo("application/json"));

		var body = CreateBody();
		Assert.That((string?)body["gameTypeConfigKey"], Is.EqualTo(GameKey));
		Assert.That((string?)body["region"], Is.EqualTo("us-east"));
		Assert.That((string?)body["friendlyName"], Is.EqualTo("mm-match-1234"));
		Assert.That((int?)body["idleTimeoutMinutes"], Is.EqualTo(15));
		Assert.That((bool?)body["autoDestroyOnProcessExit"], Is.True);
		Assert.That(body.ContainsKey("playerIps"), Is.False, "no player IPs: left out");
		Assert.That(body.ContainsKey("environmentVariables"), Is.False, "no launch arguments: left out");
		Assert.That(body.ContainsKey("serverSizeId"), Is.False);
		Assert.That(body.ContainsKey("channel"), Is.False);
		Assert.That(body.ContainsKey("organizationId"), Is.False, "an org key fills it in");
	}

	[Test]
	public async Task AllocateSendsOptionalFieldsWhenConfigured()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());

		await CreateAllocator(Config(c =>
		{
			c.ServerSizeId = 12;
			c.Channel = "production";
			c.IdleTimeoutMinutes = 30;
			c.AutoDestroyOnProcessExit = false;
			c.FriendlyNamePrefix = "ranked-";
		})).Allocate(_executionContextMock.Object, MakeAllocateRequest());

		var body = CreateBody();
		Assert.That((int?)body["serverSizeId"], Is.EqualTo(12));
		Assert.That((string?)body["channel"], Is.EqualTo("production"));
		Assert.That((int?)body["idleTimeoutMinutes"], Is.EqualTo(30));
		Assert.That((bool?)body["autoDestroyOnProcessExit"], Is.False);
		Assert.That((string?)body["friendlyName"], Is.EqualTo("ranked-match-1234"));
	}

	[Test]
	public async Task AllocateCutsFriendlyNameToTheApiLimit()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());

		await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest(matchId: new string('x', 400)));

		Assert.That(((string?)CreateBody()["friendlyName"])!.Length, Is.EqualTo(SplatterVaultAllocatorConfig.MaxFriendlyNameLength));
	}

	[Test]
	public async Task AllocateSendsMatchIdArgumentAndExtraArguments()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());

		await CreateAllocator(Config(c =>
		{
			c.MatchIdArgument = "-matchId";
			c.ExtraArguments = new Dictionary<string, string> { { "-mode", "ranked" }, { "-matchId", "overridden" } };
		})).Allocate(_executionContextMock.Object, MakeAllocateRequest(matchId: "abc-123"));

		var env = (JObject)CreateBody()["environmentVariables"]!;
		Assert.That((string?)env["-matchId"], Is.EqualTo("abc-123"), "MatchIdArgument wins over ExtraArguments");
		Assert.That((string?)env["-mode"], Is.EqualTo("ranked"));
		Assert.That(env.Count, Is.EqualTo(2));
	}

	// ── Allocate: region priority ─────────────────────────────────────

	private static SplatterVaultAllocatorConfig MappedConfig() => Config(c =>
	{
		c.DefaultArea = "us-east";
		c.AreaByRegion = new Dictionary<string, string> { { "eu-west", "europe" } };
		c.AreaByPool = new Dictionary<string, string> { { "west-pool", "us-west" } };
	});

	[TestCase("eu-west", "west-pool", "europe", TestName = "Region: QoS region wins over the pool")]
	[TestCase("eu-west", "unknown-pool", "europe", TestName = "Region: QoS region alone")]
	[TestCase("unmapped-region", "west-pool", "us-west", TestName = "Region: unmapped QoS region falls through to the pool")]
	[TestCase("", "west-pool", "us-west", TestName = "Region: empty QoS region falls through to the pool")]
	[TestCase(null, "west-pool", "us-west", TestName = "Region: no QoS region uses the pool")]
	[TestCase("", "unknown-pool", "us-east", TestName = "Region: nothing mapped uses DefaultArea")]
	[TestCase(null, null, "us-east", TestName = "Region: no region and no pool uses DefaultArea")]
	[TestCase("EU-WEST", "WEST-POOL", "europe", TestName = "Region: keys match ignoring case, even in a dictionary the studio replaced")]
	[TestCase(null, "West-Pool", "us-west", TestName = "Region: pool names match ignoring case")]
	public async Task AllocateResolvesArea(string? region, string? pool, string expected)
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());
		var properties = new Dictionary<string, object>();
		if (region != null)
			properties["Region"] = region;

		var allocation = await CreateAllocator(MappedConfig()).Allocate(_executionContextMock.Object,
			MakeAllocateRequest(poolName: pool, matchProperties: properties));

		Assert.That((string?)CreateBody()["region"], Is.EqualTo(expected));
		Assert.That(allocation.AllocationData!["region"], Is.EqualTo(expected));
	}

	[Test]
	public void DefaultAreaMapsIgnoreCase()
	{
		var config = new SplatterVaultAllocatorConfig();
		config.AreaByRegion["EU-West"] = "europe";
		config.AreaByPool["NA-Pool"] = "us-east";
		Assert.That(config.AreaByRegion.ContainsKey("eu-west"), Is.True);
		Assert.That(config.AreaByPool.ContainsKey("na-pool"), Is.True);
	}

	[Test]
	public async Task AllocateReadsRegionAsNewtonsoftToken()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());

		await CreateAllocator(MappedConfig()).Allocate(_executionContextMock.Object,
			MakeAllocateRequest(matchProperties: new Dictionary<string, object> { { "Region", new JValue("eu-west") } }));

		Assert.That((string?)CreateBody()["region"], Is.EqualTo("europe"));
	}

	[Test]
	public async Task AllocateReadsSystemTextJsonElements()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());
		using var document = System.Text.Json.JsonDocument.Parse("""
			{
			  "Region": "eu-west",
			  "Players": [
			    { "Id": "p1", "CustomData": { "player_ip": "203.0.113.5" } },
			    { "Id": "p2", "CustomData": "{\"player_ip\":\"198.51.100.7\"}" },
			    { "Id": "p3", "CustomData": { "player_ip": 7 } }
			  ]
			}
			""");
		var properties = new Dictionary<string, object>
		{
			{ "Region", document.RootElement.GetProperty("Region").Clone() },
			{ "Players", document.RootElement.GetProperty("Players").Clone() },
		};

		await CreateAllocator(MappedConfig()).Allocate(_executionContextMock.Object, MakeAllocateRequest(matchProperties: properties));

		var body = CreateBody();
		Assert.That((string?)body["region"], Is.EqualTo("europe"));
		Assert.That(body["playerIps"]!.ToObject<string[]>(), Is.EqualTo(new[] { "203.0.113.5", "198.51.100.7" }));
	}

	[Test]
	public async Task AllocateDoesNotSendAutoWithoutPlayerIps()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());

		await CreateAllocator(Config(c => c.AreaByPool = new Dictionary<string, string> { { "poolName", "AUTO" } }))
			.Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That((string?)CreateBody()["region"], Is.EqualTo("us-east"), "AUTO from Cloud Code without player IPs falls back to DefaultArea");
	}

	[Test]
	public async Task AllocateSendsAutoWithPlayerIps()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());

		await CreateAllocator(Config(c => c.DefaultArea = "AUTO")).Allocate(_executionContextMock.Object,
			MakeAllocateRequest(matchProperties: PlayersFromJson("""[{"Id":"p1","CustomData":{"player_ip":"203.0.113.5"}}]""")));

		var body = CreateBody();
		Assert.That((string?)body["region"], Is.EqualTo("AUTO"));
		Assert.That(body["playerIps"]!.ToObject<string[]>(), Is.EqualTo(new[] { "203.0.113.5" }));
	}

	[TestCase("us-east", false, true, TestName = "Area warning: an area without player IPs warns once")]
	[TestCase("latam", false, true, TestName = "Area warning: latam is an area")]
	[TestCase("us-east", true, false, TestName = "Area warning: none with player IPs")]
	[TestCase("NYC3", false, false, TestName = "Area warning: none for a region code")]
	public async Task AllocateWarnsWhenAnAreaIsPlacedFromCloudCode(string area, bool withIps, bool warns)
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());
		var properties = withIps
			? PlayersFromJson("""[{"Id":"p1","CustomData":{"player_ip":"203.0.113.5"}}]""")
			: new Dictionary<string, object>();

		await CreateAllocator(Config(c => c.DefaultArea = area)).Allocate(_executionContextMock.Object,
			MakeAllocateRequest(matchProperties: properties));

		var warnings = _logger.Collector.GetSnapshot().Count(r => r.Level == LogLevel.Warning && r.Message.Contains("Cloud Code's own address"));
		Assert.That(warnings, Is.EqualTo(warns ? 1 : 0));
	}

	// ── Allocate: player IPs ──────────────────────────────────────────

	[Test]
	public async Task AllocateReadsPlayerIpsFromJArrayAndKeepsRepeats()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());
		var properties = PlayersFromJson("""
			[
			  { "Id": "p1", "CustomData": { "player_ip": "203.0.113.5" } },
			  { "Id": "p2", "CustomData": { "player_ip": "2001:db8::1" } },
			  { "Id": "p3", "CustomData": { "player_ip": "not-an-ip" } },
			  { "Id": "p4", "CustomData": { "other": "x" } },
			  { "Id": "p5", "CustomData": null },
			  { "Id": "p6" },
			  { "Id": "p7", "CustomData": { "player_ip": "203.0.113.5" } },
			  { "Id": "p8", "CustomData": { "player_ip": 12345 } }
			]
			""");

		await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest(matchProperties: properties));

		Assert.That(CreateBody()["playerIps"]!.ToObject<string[]>(), Is.EqualTo(new[] { "203.0.113.5", "2001:db8::1", "203.0.113.5" }),
			"two players behind one address count twice: SplatterVault weighs regions by them");
	}

	[Test]
	public async Task AllocateReadsPlayerIpsFromPlainLists()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());
		var properties = new Dictionary<string, object>
		{
			{ "Region", "" },
			{
				"Players", new List<object>
				{
					new Dictionary<string, object> { { "Id", "p1" }, { "CustomData", new Dictionary<string, object> { { "player_ip", "198.51.100.7" } } } },
					new Dictionary<string, object> { { "id", "p2" }, { "customData", new Dictionary<string, object> { { "PLAYER_IP", "203.0.113.9" } } } },
					new Dictionary<string, object> { { "Id", "p3" }, { "CustomData", new JObject { ["player_ip"] = "203.0.113.10" } } },
					new Dictionary<string, object> { { "Id", "p4" }, { "CustomData", """{"player_ip":"203.0.113.11"}""" } },
					new TypedPlayer { Id = "p5", CustomData = new Dictionary<string, object> { { "player_ip", "203.0.113.12" } } },
				}
			},
		};

		await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest(matchProperties: properties));

		Assert.That(CreateBody()["playerIps"]!.ToObject<string[]>(),
			Is.EqualTo(new[] { "198.51.100.7", "203.0.113.9", "203.0.113.10", "203.0.113.11", "203.0.113.12" }));
	}

	[Test]
	public async Task AllocateSendsAtMost32PlayerIps()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());
		var players = new JArray(Enumerable.Range(1, 40).Select(i =>
			new JObject { ["Id"] = $"p{i}", ["CustomData"] = new JObject { ["player_ip"] = i % 2 == 0 ? "203.0.113.200" : $"203.0.113.{i}" } }));

		await CreateAllocator().Allocate(_executionContextMock.Object,
			MakeAllocateRequest(matchProperties: new Dictionary<string, object> { { "Players", players } }));

		var ips = CreateBody()["playerIps"]!.ToObject<string[]>()!;
		Assert.That(ips, Has.Length.EqualTo(32), "repeats count toward the cap of 32");
		Assert.That(ips[0], Is.EqualTo("203.0.113.1"));
		Assert.That(ips[1], Is.EqualTo("203.0.113.200"));
		Assert.That(ips.Count(ip => ip == "203.0.113.200"), Is.EqualTo(16));
	}

	[Test]
	public async Task AllocateUsesConfiguredPlayerIpKeyOrNone()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());
		var properties = PlayersFromJson("""[{"Id":"p1","CustomData":{"player_ip":"203.0.113.5","ip":"198.51.100.1"}}]""");

		await CreateAllocator(Config(c => c.PlayerIpCustomDataKey = "ip"))
			.Allocate(_executionContextMock.Object, MakeAllocateRequest(matchProperties: properties));
		Assert.That(CreateBody()["playerIps"]!.ToObject<string[]>(), Is.EqualTo(new[] { "198.51.100.1" }));

		_handler.Requests.Clear();
		await CreateAllocator(Config(c => c.PlayerIpCustomDataKey = null))
			.Allocate(_executionContextMock.Object, MakeAllocateRequest(matchProperties: properties));
		Assert.That(CreateBody().ContainsKey("playerIps"), Is.False, "null PlayerIpCustomDataKey turns player IPs off");
	}

	// ── Allocate: configuration and input errors ──────────────────────

	[TestCase("your-game-key")]
	[TestCase("")]
	[TestCase("   ")]
	public async Task AllocateFailsClearlyWhenGameKeyIsNotSet(string gameKey)
	{
		var allocation = await CreateAllocator(Config(c => c.GameKey = gameKey))
			.Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		Assert.That(allocation.Message, Does.Contain("GameKey is not set"));
		Assert.That(_handler.Requests, Is.Empty, "nothing is sent");
	}

	[TestCase("http://api.example.test/rest")]
	[TestCase("ftp://api.example.test/rest")]
	[TestCase("not a url")]
	[TestCase("")]
	public async Task AllocateAndPollRefuseAnApiBaseUrlThatIsNotHttps(string url)
	{
		var allocator = CreateAllocator(Config(c => c.ApiBaseUrl = url));

		var allocation = await allocator.Allocate(_executionContextMock.Object, MakeAllocateRequest());
		var poll = await allocator.Poll(_executionContextMock.Object, MakePollRequest(981L));

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		Assert.That(allocation.Message, Does.Contain("ApiBaseUrl"));
		Assert.That(poll.Status, Is.EqualTo(PollStatus.Error));
		Assert.That(poll.Message, Does.Contain("ApiBaseUrl"));
		Assert.That(_handler.Requests, Is.Empty, "the key never goes over plain http");
		_secretClientMock.Verify(s => s.GetSecret(It.IsAny<IExecutionContext>(), It.IsAny<string>()), Times.Never);
	}

	[TestCase("http://localhost:3000/rest")]
	[TestCase("http://127.0.0.1:3000/rest")]
	public async Task AllocateAllowsPlainHttpOnLocalhost(string url)
	{
		var allocation = await CreateAllocator(Config(c => c.ApiBaseUrl = url)).Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Message ?? "", Does.Not.Contain("ApiBaseUrl"));
		Assert.That(_handler.Requests, Is.Not.Empty);
	}

	[Test]
	public async Task AllocateFailsClearlyWhenSecretIsMissing()
	{
		_secretClientMock.Setup(s => s.GetSecret(_executionContextMock.Object, It.IsAny<string>()))
			.ThrowsAsync(new InvalidOperationException("secret not found"));

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		Assert.That(allocation.Message, Does.Contain("SPLATTERVAULT_API_KEY"));
		Assert.That(_handler.Requests, Is.Empty);
	}

	[Test]
	public async Task AllocateFailsWhenSecretIsEmpty()
	{
		_secretClientMock.Setup(s => s.GetSecret(_executionContextMock.Object, It.IsAny<string>()))
			.ReturnsAsync(new Secret(" "));

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		Assert.That(allocation.Message, Does.Contain("SPLATTERVAULT_API_KEY"));
		Assert.That(_handler.Requests, Is.Empty);
	}

	[Test]
	public async Task AllocateFailsWithoutARequestOrMatchId()
	{
		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, null!);
		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));

		allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest(matchId: ""));
		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		Assert.That(allocation.Message, Does.Contain("match id"));
		Assert.That(_handler.Requests, Is.Empty);
	}

	// ── Allocate: refusals ────────────────────────────────────────────

	[TestCase(HttpStatusCode.BadRequest, """{"name":"BAD_REQUEST","message":"Unknown region XYZ","status":400,"errors":[]}""", "SplatterVault 400: Unknown region XYZ")]
	[TestCase(HttpStatusCode.Forbidden, """{"name":"FORBIDDEN","message":"This key may not start servers for this game","status":403,"code":"api_key_game_not_allowed"}""", "SplatterVault 403: This key may not start servers for this game")]
	[TestCase(HttpStatusCode.Unauthorized, "Invalid API key", "SplatterVault 401: Invalid API key")]
	[TestCase(HttpStatusCode.NotImplemented, "<html>nope</html>", "SplatterVault 501: Not Implemented")]
	public async Task AllocateMapsRefusalsToError(HttpStatusCode status, string body, string expected)
	{
		_handler.On(HttpMethod.Post, CreatePath, status, body);

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		Assert.That(allocation.Message, Is.EqualTo(expected));
		Assert.That(Count(HttpMethod.Post, CreatePath), Is.EqualTo(1), "a refused create is not retried");
		Assert.That(Count(HttpMethod.Get, ListPath), Is.EqualTo(1), "only the look-up before the create");
	}

	[TestCase(HttpStatusCode.TooManyRequests, """{"name":"TOO_MANY_REQUESTS","message":"Too many starts","status":429,"code":"api_key_rate_limit"}""")]
	[TestCase(HttpStatusCode.ServiceUnavailable, "<html>bad gateway</html>")]
	[TestCase(HttpStatusCode.RequestTimeout, """{"success":false,"error":"Request timed out"}""")]
	public async Task AllocateRetriesAPassingRefusalOnce(HttpStatusCode status, string body)
	{
		_handler.Once(HttpMethod.Post, CreatePath, status, body);
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Created), allocation.Message);
		Assert.That(Count(HttpMethod.Post, CreatePath), Is.EqualTo(2));
		Assert.That(_delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(1) }), "no Retry-After: waits a second");
	}

	[Test]
	public async Task AllocateHonoursRetryAfterThatFits()
	{
		_handler.Once(HttpMethod.Post, CreatePath, HttpStatusCode.TooManyRequests,
			"""{"name":"TOO_MANY_REQUESTS","message":"Too many starts","status":429}""", retryAfterSeconds: 3);
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Created), allocation.Message);
		Assert.That(_delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(3) }));
	}

	[Test]
	public async Task AllocateFailsWhenRetryAfterDoesNotFit()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.TooManyRequests,
			"""{"name":"TOO_MANY_REQUESTS","message":"Too many starts","status":429}""", retryAfterSeconds: 30);

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		Assert.That(allocation.Message, Does.StartWith("SplatterVault 429: Too many starts. No server was started."));
		Assert.That(allocation.Message, Does.Contain("wait 30 s"));
		Assert.That(Count(HttpMethod.Post, CreatePath), Is.EqualTo(1));
		Assert.That(_delays, Is.Empty);
	}

	[Test]
	public async Task AllocateFailsWhenRefusedTwice()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.ServiceUnavailable, "<html>busy</html>");

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		Assert.That(allocation.Message, Is.EqualTo("SplatterVault 503: Service Unavailable. No server was started; SplatterVault refused twice, so try again later."));
		Assert.That(Count(HttpMethod.Post, CreatePath), Is.EqualTo(2), "one retry only");
		Assert.That(Count(HttpMethod.Get, ListPath), Is.EqualTo(1), "a refusal created nothing: no look-up after it");
	}

	// ── Allocate: an earlier invocation already started the server ────

	[Test]
	public async Task AllocateTakesTheSessionAnEarlierInvocationStarted()
	{
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.OK, ListJson(
			SessionJson(id: 700, status: "Active", friendlyName: "mm-other-match"),
			SessionJson(id: 981, status: "Pending", friendlyName: "mm-match-1234")));

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Created), allocation.Message);
		Assert.That(allocation.AllocationData!["sessionId"], Is.EqualTo(981L));
		Assert.That(Count(HttpMethod.Post, CreatePath), Is.EqualTo(0), "no second server");

		var list = _handler.Requests.Single();
		Assert.That(list.Url, Is.EqualTo(BaseUrl + "/credits/sessions?status=Pending%2CActive"));
		Assert.That(list.Url, Does.Not.Contain("organizationId"), "no organizationId: needs no permission beyond Create sessions");
		Assert.That(list.ApiKey, Is.EqualTo(ApiKey));
	}

	[Test]
	public async Task AllocatePicksTheNewestOfDuplicateSessions()
	{
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.OK, ListJson(
			SessionJson(id: 981, status: "Active"),
			SessionJson(id: 990, status: "Pending"),
			SessionJson(id: 985, status: "Active")));

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.AllocationData!["sessionId"], Is.EqualTo(990L));
	}

	[Test]
	public async Task AllocateOnlyTakesSessionsOfItsOwnGameOnceItKnowsTheGame()
	{
		// Learn the game's id (62) from a session this module created.
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson(id: 500, friendlyName: "mm-first", gameId: 62));
		await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest(matchId: "first"));

		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.OK, ListJson(
			SessionJson(id: 990, status: "Pending", gameId: 99),
			SessionJson(id: 981, status: "Pending", gameId: 62)));
		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.AllocationData!["sessionId"], Is.EqualTo(981L), "the newer session is another game's");
	}

	[Test]
	public async Task AllocateCreatesWhenTheLookUpFindsGarbage()
	{
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.OK, """{"unexpected":true}""");
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Created), allocation.Message);
		Assert.That(Count(HttpMethod.Post, CreatePath), Is.EqualTo(1), "a 2xx list with garbage counts as not found");
	}

	[Test]
	public async Task AllocateCreatesWhenTheLookUpIsRefused()
	{
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.Forbidden, """{"name":"FORBIDDEN","message":"no","status":403}""");
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Created), allocation.Message);
		Assert.That(AllLogText().Any(l => l.Contains("Could not check for an existing")), Is.True);
	}

	// ── Allocate: lost answer ─────────────────────────────────────────

	[Test]
	public async Task AllocateFindsSessionAfterTimeout()
	{
		_handler.Throw(HttpMethod.Post, CreatePath, new TaskCanceledException("timed out", new TimeoutException()));
		_handler.Once(HttpMethod.Get, ListPath, HttpStatusCode.OK, "[]");
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.OK, ListJson(
			SessionJson(id: 700, status: "Active", friendlyName: "mm-other-match"),
			SessionJson(id: 981, status: "Pending", friendlyName: "mm-match-1234")));

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Created), allocation.Message);
		Assert.That(allocation.AllocationData!["sessionId"], Is.EqualTo(981L));
		Assert.That(Count(HttpMethod.Post, CreatePath), Is.EqualTo(1), "the create is never sent twice");
		Assert.That(_handler.Requests.Select(r => r.Method), Is.EqualTo(new[] { HttpMethod.Get, HttpMethod.Post, HttpMethod.Get }));
		Assert.That(_delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(1) }), "waits a second before looking");
	}

	[TestCase(HttpStatusCode.BadGateway)]
	[TestCase(HttpStatusCode.GatewayTimeout)]
	[TestCase(HttpStatusCode.InternalServerError)]
	public async Task AllocateFindsSessionAfterOutcomeUnknownStatus(HttpStatusCode status)
	{
		_handler.On(HttpMethod.Post, CreatePath, status, "<html>proxy</html>");
		_handler.Once(HttpMethod.Get, ListPath, HttpStatusCode.OK, "[]");
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.OK, ListJson(SessionJson(id: 981)));

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Created), allocation.Message);
		Assert.That(allocation.AllocationData!["sessionId"], Is.EqualTo(981L));
		Assert.That(Count(HttpMethod.Post, CreatePath), Is.EqualTo(1));
	}

	[TestCase("")]
	[TestCase("{not json")]
	[TestCase("""{"id":"not-a-number"}""")]
	public async Task AllocateLooksUpAfterACreatedAnswerItCannotRead(string body)
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, body);
		_handler.Once(HttpMethod.Get, ListPath, HttpStatusCode.OK, "[]");
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.OK, ListJson(SessionJson(id: 981)));

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Created), allocation.Message);
		Assert.That(allocation.AllocationData!["sessionId"], Is.EqualTo(981L));
		Assert.That(Count(HttpMethod.Post, CreatePath), Is.EqualTo(1));
	}

	[Test]
	public async Task AllocateSkipsAnUnreadableRowOfTheList()
	{
		_handler.Throw(HttpMethod.Post, CreatePath, new HttpRequestException("connection reset"));
		_handler.Once(HttpMethod.Get, ListPath, HttpStatusCode.OK, "[]");
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.OK,
			"[" + """{"id":"oops","friendlyName":"mm-match-1234","ready":"maybe"}""" + "," + """{"id":990,"friendlyName":"mm-match-1234","readyDeadlineAt":"not a date"}""" + ","
			+ SessionJson(id: 981) + ", 42, null]");

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Created), allocation.Message);
		Assert.That(allocation.AllocationData!["sessionId"], Is.EqualTo(981L), "bad rows are skipped, the good one is found");
	}

	[Test]
	public async Task AllocateReturnsErrorWhenLostCreateIsNotFound()
	{
		_handler.Throw(HttpMethod.Post, CreatePath, new HttpRequestException("connection reset"));
		_handler.Once(HttpMethod.Get, ListPath, HttpStatusCode.OK, "[]");
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.OK, ListJson(
			SessionJson(id: 700, status: "Active", friendlyName: "mm-other-match"),
			SessionJson(id: 650, status: "Not Active", friendlyName: "mm-match-1234", stopReason: "GAME_CRASH")));

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		Assert.That(allocation.Message, Does.Contain("no session named \"mm-match-1234\""));
		Assert.That(Count(HttpMethod.Post, CreatePath), Is.EqualTo(1));
	}

	[Test]
	public async Task AllocateReturnsErrorWhenTheListAfterALostCreateIsGarbage()
	{
		_handler.Throw(HttpMethod.Post, CreatePath, new TaskCanceledException());
		_handler.Once(HttpMethod.Get, ListPath, HttpStatusCode.OK, "[]");
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.OK, "<html>oops</html>");

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		Assert.That(allocation.Message, Does.Contain("no session named"));
	}

	[Test]
	public async Task AllocateReturnsErrorWhenKeyMayNotList()
	{
		_handler.Throw(HttpMethod.Post, CreatePath, new TaskCanceledException());
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.Forbidden,
			"""{"name":"FORBIDDEN","message":"You do not have access to this organization's sessions","status":403}""");

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		Assert.That(allocation.Message, Does.Contain("may not list sessions"));
		Assert.That(allocation.Message, Does.Contain("SplatterVault 403"));
	}

	[Test]
	public async Task AllocateReturnsErrorWhenListAlsoTimesOut()
	{
		_handler.Throw(HttpMethod.Post, CreatePath, new TaskCanceledException());
		_handler.Throw(HttpMethod.Get, ListPath, new TaskCanceledException());

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		Assert.That(allocation.Message, Does.Contain("could not be looked up"));
		Assert.That(Count(HttpMethod.Post, CreatePath), Is.EqualTo(1));
	}

	// ── Budget ────────────────────────────────────────────────────────

	[Test]
	public async Task AllocateSkipsTheLookUpWhenNoTimeIsLeftAfterALostCreate()
	{
		_handler.On(HttpMethod.Post, CreatePath, () =>
		{
			_clock.Advance(TimeSpan.FromSeconds(11.5));
			throw new TaskCanceledException("timed out", new TimeoutException());
		});

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		Assert.That(allocation.Message, Does.Contain("no time left to look for session \"mm-match-1234\""));
		Assert.That(_handler.Requests.Select(r => r.Method), Is.EqualTo(new[] { HttpMethod.Get, HttpMethod.Post }), "no look-up after the create");
		Assert.That(_delays, Is.Empty, "no wait either");
	}

	[Test]
	public async Task AllocateLooksUpWithoutWaitingWhenOnlyALittleTimeIsLeft()
	{
		_handler.On(HttpMethod.Post, CreatePath, () =>
		{
			_clock.Advance(TimeSpan.FromSeconds(10.5));
			throw new HttpRequestException("reset");
		});
		_handler.Once(HttpMethod.Get, ListPath, HttpStatusCode.OK, "[]");
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.OK, ListJson(SessionJson(id: 981)));

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Created), allocation.Message);
		Assert.That(_delays, Is.Empty, "1.5 s left: no room for the 1 s wait plus a call");
	}

	[Test]
	public async Task AllocateFailsWhenTheSecretIsSlow()
	{
		var never = new TaskCompletionSource<Secret>();
		_secretClientMock.Setup(s => s.GetSecret(_executionContextMock.Object, It.IsAny<string>())).Returns(never.Task);

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		Assert.That(allocation.Message, Does.Contain("took longer than 3 s"));
		Assert.That(_delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(3) }));
		Assert.That(_handler.Requests, Is.Empty);
	}

	[Test]
	public async Task AllocateStillCreatesAfterASlowLookUp()
	{
		_handler.On(HttpMethod.Get, ListPath, () =>
		{
			_clock.Advance(TimeSpan.FromSeconds(3));
			throw new TaskCanceledException();
		});
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Created), allocation.Message);
	}

	[Test]
	public async Task PollSkipsTheStopWhenNoTimeIsLeft()
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", () =>
		{
			_clock.Advance(TimeSpan.FromSeconds(11.5));
			return Json(HttpStatusCode.OK, SessionJson(status: "Active", ready: false, host: "203.0.113.42", port: 8100));
		});

		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-301)));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Error));
		Assert.That(poll.Message, Does.Contain("no time left to stop it"));
		Assert.That(_handler.Requests.Select(r => r.Method), Is.EqualTo(new[] { HttpMethod.Get }), "no stop");
	}

	// ── Poll: readiness ───────────────────────────────────────────────

	[Test]
	public async Task PollReturnsPendingWhileStarting()
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Pending"));

		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Pending));
		var request = _handler.Requests.Single();
		Assert.That(request.Url, Is.EqualTo(BaseUrl + "/game-sessions/981?slim=true"));
		Assert.That(request.ApiKey, Is.EqualTo(ApiKey));
	}

	[Test]
	public async Task PollWaitsForTheGameWhileAColdServerIsActiveButNotReady()
	{
		// A cold server turns Active as soon as it has an address, before the game has booted.
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: false,
			readyDeadlineAt: null, host: "203.0.113.42", port: 8100));

		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Pending));
	}

	[Test]
	public async Task PollWaitsForTheGameReadySignal()
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: false,
			readyDeadlineAt: _clock.GetUtcNow().AddMinutes(4), host: "203.0.113.42", port: 8100));

		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Pending));
	}

	[Test]
	public async Task PollWaitsForTheConnectionPort()
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: true,
			host: "203.0.113.42", port: null));

		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Pending));
	}

	[Test]
	public async Task PollReturnsAllocatedWhenReady()
	{
		var ports = JArray.Parse("""
			[
			  { "id": "game", "label": "Game", "port": 8100, "protocol": "udp" },
			  { "id": "query", "label": "Query", "port": 27015 },
			  { "id": "", "label": "No id", "port": 1 },
			  { "id": "rcon", "label": "No port" }
			]
			""");
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: true,
			host: "203.0.113.42", port: 8100, url: "wss://203.0.113.42:8100", code: "ABCD12", password: "hunter2", ports: ports));

		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Allocated), poll.Message);
		Assert.That(poll.AssignmentData!.Type, Is.EqualTo(AssignmentType.IpPort));
		Assert.That(poll.AssignmentData.Ip, Is.EqualTo("203.0.113.42"));
		Assert.That(poll.AssignmentData.Port, Is.EqualTo(8100));
		var data = poll.AssignmentData.CustomData!;
		Assert.That(data["sessionId"], Is.EqualTo(981L));
		Assert.That(data["host"], Is.EqualTo("203.0.113.42"));
		Assert.That(data["url"], Is.EqualTo("wss://203.0.113.42:8100"));
		Assert.That(data["code"], Is.EqualTo("ABCD12"));
		Assert.That(data["password"], Is.EqualTo("hunter2"));
		Assert.That(data["port_game"], Is.EqualTo(8100));
		Assert.That(data["port_query"], Is.EqualTo(27015));
		Assert.That(data.Keys, Is.EquivalentTo(new[] { "sessionId", "host", "url", "code", "password", "port_game", "port_query" }));
	}

	[Test]
	public async Task PollLeavesOutMissingUrlCodeAndPassword()
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: true,
			host: "game.example.test", port: 7777));

		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Allocated));
		Assert.That(poll.AssignmentData!.Ip, Is.EqualTo("game.example.test"), "no IP known: the host name as is");
		Assert.That(poll.AssignmentData.CustomData!.Keys, Is.EquivalentTo(new[] { "sessionId", "host" }));
	}

	[TestCase(true, "203.0.113.42", TestName = "Address: PreferIpAddress hands out the IP for a host name")]
	[TestCase(false, "s981.example.test", TestName = "Address: PreferIpAddress off hands out the host name")]
	public async Task PollHandsOutTheIpAddressForAHostName(bool preferIp, string expected)
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: true,
			host: "s981.example.test", port: 8100, slaveIp: "203.0.113.42"));

		var poll = await CreateAllocator(Config(c => c.PreferIpAddress = preferIp)).Poll(_executionContextMock.Object, MakePollRequest(981L));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Allocated));
		Assert.That(poll.AssignmentData!.Ip, Is.EqualTo(expected));
		Assert.That(poll.AssignmentData.CustomData!["host"], Is.EqualTo("s981.example.test"));
	}

	[Test]
	public async Task PollWaitsForTheSecureUrlWhenRequired()
	{
		var allocator = CreateAllocator(Config(c => c.RequireSecureUrl = true));
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: true,
			host: "203.0.113.42", port: 8100));

		var poll = await allocator.Poll(_executionContextMock.Object, MakePollRequest(981L));
		Assert.That(poll.Status, Is.EqualTo(PollStatus.Pending), "no wss:// address yet");

		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: true,
			host: "203.0.113.42", port: 8100, url: "wss://203.0.113.42:8100"));
		poll = await allocator.Poll(_executionContextMock.Object, MakePollRequest(981L));
		Assert.That(poll.Status, Is.EqualTo(PollStatus.Allocated));
		Assert.That(poll.AssignmentData!.CustomData!["url"], Is.EqualTo("wss://203.0.113.42:8100"));
	}

	[TestCase(false, PollStatus.Pending, TestName = "Ready deadline: passed, fallback off: still Pending")]
	[TestCase(true, PollStatus.Allocated, TestName = "Ready deadline: passed, fallback on: Allocated")]
	public async Task PollUsesThePassedReadyDeadlineOnlyWithTheFallback(bool fallback, PollStatus expected)
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: false,
			readyDeadlineAt: _clock.GetUtcNow().AddSeconds(-5), host: "203.0.113.42", port: 8100));

		var poll = await CreateAllocator(Config(c => c.AllowReadyDeadlineFallback = fallback)).Poll(_executionContextMock.Object, MakePollRequest(981L));

		Assert.That(poll.Status, Is.EqualTo(expected));
	}

	[Test]
	public async Task PollWithTheFallbackStillWaitsForADeadlineNotYetPassed()
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: false,
			readyDeadlineAt: _clock.GetUtcNow().AddSeconds(5), host: "203.0.113.42", port: 8100));

		var poll = await CreateAllocator(Config(c => c.AllowReadyDeadlineFallback = true)).Poll(_executionContextMock.Object, MakePollRequest(981L));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Pending));
	}

	[TestCase(false, PollStatus.Pending, TestName = "Missing ready field, fallback off: not ready")]
	[TestCase(true, PollStatus.Allocated, TestName = "Missing ready field, fallback on: ready")]
	public async Task PollTreatsAMissingReadyFieldAsNotReadyUnlessTheFallbackIsOn(bool fallback, PollStatus expected)
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", includeReady: false,
			host: "203.0.113.42", port: 8100));

		var poll = await CreateAllocator(Config(c => c.AllowReadyDeadlineFallback = fallback)).Poll(_executionContextMock.Object, MakePollRequest(981L));

		Assert.That(poll.Status, Is.EqualTo(expected));
	}

	[TestCase("Not Active", "GAME_CRASH")]
	[TestCase("Not Active", null)]
	[TestCase("Active", "INSUFFICIENT_CREDITS")]
	public async Task PollReturnsErrorWhenSessionEnded(string status, string? stopReason)
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: status, ready: true,
			stopReason: stopReason, host: "203.0.113.42", port: 8100));

		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Error));
		Assert.That(poll.Message, Does.Contain("ended before it was ready"));
		if (stopReason != null)
			Assert.That(poll.Message, Does.Contain(stopReason));
	}

	// ── Poll: failures ────────────────────────────────────────────────

	[TestCase(HttpStatusCode.InternalServerError)]
	[TestCase(HttpStatusCode.BadGateway)]
	[TestCase(HttpStatusCode.ServiceUnavailable)]
	[TestCase(HttpStatusCode.GatewayTimeout)]
	[TestCase(HttpStatusCode.TooManyRequests)]
	[TestCase(HttpStatusCode.RequestTimeout)]
	public async Task PollReturnsPendingOnTransientStatus(HttpStatusCode status)
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", status, """{"name":"ERROR","message":"try later"}""");

		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Pending));
	}

	[Test]
	public async Task PollReturnsPendingOnTimeoutAndNetworkError()
	{
		_handler.Throw(HttpMethod.Get, "/rest/game-sessions/981", new TaskCanceledException("timed out", new TimeoutException()));
		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L));
		Assert.That(poll.Status, Is.EqualTo(PollStatus.Pending));

		_handler.Throw(HttpMethod.Get, "/rest/game-sessions/981", new HttpRequestException("connection refused"));
		poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L));
		Assert.That(poll.Status, Is.EqualTo(PollStatus.Pending));
	}

	[TestCase(HttpStatusCode.NotFound, "Game session not found")]
	[TestCase(HttpStatusCode.Unauthorized, "Invalid API key")]
	[TestCase(HttpStatusCode.Forbidden, "Not authorized to view this session")]
	public async Task PollReturnsErrorOnFatalStatus(HttpStatusCode status, string message)
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", status, JsonConvert.SerializeObject(new { name = "X", message, status = (int)status }));

		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Error));
		Assert.That(poll.Message, Is.EqualTo($"SplatterVault {(int)status}: {message}"));
		Assert.That(_handler.Requests.Any(r => r.Method != HttpMethod.Get), Is.False, "no clean-up for a refused read");
	}

	// ── Poll: giving up after MaxAllocationSeconds ────────────────────

	[Test]
	public async Task PollStopsAnActiveSessionAfterMaxAllocationSeconds()
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: false,
			readyDeadlineAt: _clock.GetUtcNow().AddMinutes(4), host: "203.0.113.42", port: 8100));
		_handler.On(HttpMethod.Post, "/rest/credits/sessions/981/stop", HttpStatusCode.OK, """{"session":{"id":981},"totalHours":0.1,"totalCost":0.2}""");

		var poll = await CreateAllocator(Config(c => c.MaxAllocationSeconds = 120)).Poll(_executionContextMock.Object,
			MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-121)));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Error));
		Assert.That(poll.Message, Is.EqualTo("SplatterVault session 981 was not ready within 120 s; it was stopped."));
		var stop = _handler.Requests.Single(r => r.Method == HttpMethod.Post);
		Assert.That(stop.Url, Is.EqualTo(BaseUrl + "/credits/sessions/981/stop"));
		Assert.That(stop.ApiKey, Is.EqualTo(ApiKey));
		Assert.That(_handler.Requests.Any(r => r.Method == HttpMethod.Delete), Is.False);
	}

	[TestCase("Pending")]
	[TestCase("Scheduled")]
	public async Task PollDeletesASessionStillStartingAfterMaxAllocationSeconds(string status)
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: status));
		_handler.On(HttpMethod.Delete, "/rest/subscriptions/sessions/981", HttpStatusCode.OK, """{"message":"Session deleted and droplet destroyed"}""");

		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-301)));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Error));
		Assert.That(poll.Message, Does.EndWith("it was deleted while still starting."));
		var delete = _handler.Requests.Single(r => r.Method == HttpMethod.Delete);
		Assert.That(delete.Url, Is.EqualTo(BaseUrl + "/subscriptions/sessions/981"));
		Assert.That(delete.ApiKey, Is.EqualTo(ApiKey));
		Assert.That(_handler.Requests.Any(r => r.Method == HttpMethod.Post), Is.False, "a Pending session cannot be stopped");
	}

	[Test]
	public async Task PollTriesTheDeleteWhenTheStatusIsUnknownAndTheStopIsRefused()
	{
		_handler.Throw(HttpMethod.Get, "/rest/game-sessions/981", new TaskCanceledException());
		_handler.On(HttpMethod.Post, "/rest/credits/sessions/981/stop", HttpStatusCode.BadRequest,
			"""{"name":"BAD_REQUEST","message":"Can only stop active sessions","status":400}""");
		_handler.On(HttpMethod.Delete, "/rest/subscriptions/sessions/981", HttpStatusCode.OK, "{}");

		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-301)));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Error));
		Assert.That(poll.Message, Does.EndWith("it was deleted while still starting."));
		Assert.That(Count(HttpMethod.Post, "/rest/credits/sessions/981/stop"), Is.EqualTo(1));
		Assert.That(Count(HttpMethod.Delete, "/rest/subscriptions/sessions/981"), Is.EqualTo(1));
	}

	[Test]
	public async Task PollFailsAfterMaxAllocationSecondsEvenWhenTheCleanUpIsRefused()
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: false, host: "203.0.113.42", port: 8100));
		_handler.On(HttpMethod.Post, "/rest/credits/sessions/981/stop", HttpStatusCode.Forbidden,
			"""{"name":"FORBIDDEN","message":"This session is not owned by you","status":403}""");

		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-301)));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Error));
		Assert.That(poll.Message, Does.Contain("could not be stopped (SplatterVault 403: This session is not owned by you)"));
		Assert.That(poll.Message, Does.Contain("stops itself after 15 minutes"));
		Assert.That(_handler.Requests.Any(r => r.Method == HttpMethod.Delete), Is.False, "an Active session is never deleted");
	}

	// ── Poll: the ready deadline fallback past MaxAllocationSeconds ────

	[Test]
	public async Task PollWithTheFallbackHandsOutAServerWhoseDeadlinePassedAfterMaxAllocationSeconds()
	{
		// Server up 95 s after the match was made: its deadline (up + 300 s) passed 5 s ago, 95 s past MaxAllocationSeconds.
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: false,
			readyDeadlineAt: _clock.GetUtcNow().AddSeconds(-5), host: "203.0.113.42", port: 8100));

		var poll = await CreateAllocator(Config(c => c.AllowReadyDeadlineFallback = true)).Poll(_executionContextMock.Object,
			MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-400)));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Allocated));
		Assert.That(_handler.Requests.Any(r => r.Method != HttpMethod.Get), Is.False, "no clean-up");
	}

	[Test]
	public async Task PollWithTheFallbackKeepsWaitingPastMaxAllocationSecondsForTheDeadline()
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: false,
			readyDeadlineAt: _clock.GetUtcNow().AddSeconds(60), host: "203.0.113.42", port: 8100));
		var allocator = CreateAllocator(Config(c => c.AllowReadyDeadlineFallback = true));
		var createdAt = _clock.GetUtcNow().AddSeconds(-301);

		var poll = await allocator.Poll(_executionContextMock.Object, MakePollRequest(981L, createdAt));
		Assert.That(poll.Status, Is.EqualTo(PollStatus.Pending), "deadline not passed yet");

		_clock.Advance(TimeSpan.FromSeconds(61));
		poll = await allocator.Poll(_executionContextMock.Object, MakePollRequest(981L, createdAt));
		Assert.That(poll.Status, Is.EqualTo(PollStatus.Allocated), "deadline passed: the fallback hands it out");
		Assert.That(_handler.Requests.Any(r => r.Method != HttpMethod.Get), Is.False, "no clean-up");
	}

	[TestCase(60, TestName = "Fallback off, deadline not passed: gives up at MaxAllocationSeconds")]
	[TestCase(-5, TestName = "Fallback off, deadline passed: gives up at MaxAllocationSeconds")]
	public async Task PollWithoutTheFallbackStillGivesUpAtMaxAllocationSeconds(int deadlineInSeconds)
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: false,
			readyDeadlineAt: _clock.GetUtcNow().AddSeconds(deadlineInSeconds), host: "203.0.113.42", port: 8100));
		_handler.On(HttpMethod.Post, "/rest/credits/sessions/981/stop", HttpStatusCode.OK, """{"session":{"id":981},"totalHours":0.1,"totalCost":0.2}""");

		var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-301)));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Error));
		Assert.That(poll.Message, Is.EqualTo("SplatterVault session 981 was not ready within 300 s; it was stopped."));
		Assert.That(Count(HttpMethod.Post, "/rest/credits/sessions/981/stop"), Is.EqualTo(1));
	}

	[Test]
	public async Task PollWithTheFallbackGivesUpAtTheCapPastMaxAllocationSeconds()
	{
		// A deadline far off (a server that came up late) is waited for at most 15 minutes past MaxAllocationSeconds.
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: false,
			readyDeadlineAt: _clock.GetUtcNow().AddMinutes(10), host: "203.0.113.42", port: 8100));
		_handler.On(HttpMethod.Post, "/rest/credits/sessions/981/stop", HttpStatusCode.OK, """{"session":{"id":981},"totalHours":0.1,"totalCost":0.2}""");
		var allocator = CreateAllocator(Config(c => c.AllowReadyDeadlineFallback = true));
		var cap = 300 + (int)SplatterVaultAllocator.MaxReadyDeadlineWait.TotalSeconds;

		var poll = await allocator.Poll(_executionContextMock.Object, MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-cap)));
		Assert.That(poll.Status, Is.EqualTo(PollStatus.Pending), "at the cap, not past it");

		poll = await allocator.Poll(_executionContextMock.Object, MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-cap - 1)));
		Assert.That(poll.Status, Is.EqualTo(PollStatus.Error));
		Assert.That(poll.Message, Is.EqualTo($"SplatterVault session 981 was not ready by its ready deadline (waited {cap + 1} s); it was stopped."));
		Assert.That(Count(HttpMethod.Post, "/rest/credits/sessions/981/stop"), Is.EqualTo(1));
	}

	[Test]
	public async Task PollWithTheFallbackGivesUpShortlyAfterAPassedDeadlineItCannotHandOut()
	{
		// Deadline passed but the session has no port yet: the fallback cannot hand it out. Poll waits the margin, then cleans up.
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: false,
			readyDeadlineAt: _clock.GetUtcNow() - SplatterVaultAllocator.ReadyDeadlineMargin, host: "203.0.113.42"));
		_handler.On(HttpMethod.Post, "/rest/credits/sessions/981/stop", HttpStatusCode.OK, """{"session":{"id":981},"totalHours":0.1,"totalCost":0.2}""");
		var allocator = CreateAllocator(Config(c => c.AllowReadyDeadlineFallback = true));

		var poll = await allocator.Poll(_executionContextMock.Object, MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-420)));
		Assert.That(poll.Status, Is.EqualTo(PollStatus.Pending), "within the margin");

		_clock.Advance(TimeSpan.FromSeconds(1));
		poll = await allocator.Poll(_executionContextMock.Object, MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-421)));
		Assert.That(poll.Status, Is.EqualTo(PollStatus.Error));
		Assert.That(poll.Message, Does.StartWith("SplatterVault session 981 was not ready by its ready deadline (waited 421 s)"));
	}

	[Test]
	public async Task PollWithTheFallbackStillDeletesAServerNotUpByMaxAllocationSeconds()
	{
		// No readyDeadlineAt yet (the server is not up): nothing to wait for past MaxAllocationSeconds.
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Pending"));
		_handler.On(HttpMethod.Delete, "/rest/subscriptions/sessions/981", HttpStatusCode.OK, "{}");

		var poll = await CreateAllocator(Config(c => c.AllowReadyDeadlineFallback = true)).Poll(_executionContextMock.Object,
			MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-301)));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Error));
		Assert.That(poll.Message, Is.EqualTo("SplatterVault session 981 was not ready within 300 s; it was deleted while still starting."));
	}

	[Test]
	public async Task PollWithTheFallbackWaitsOutAFailedReadPastMaxAllocationSecondsUntilTheCap()
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.ServiceUnavailable, """{"name":"ERROR","message":"try later"}""");
		_handler.On(HttpMethod.Post, "/rest/credits/sessions/981/stop", HttpStatusCode.OK, """{"session":{"id":981},"totalHours":0.1,"totalCost":0.2}""");
		var allocator = CreateAllocator(Config(c => c.AllowReadyDeadlineFallback = true));
		var cap = 300 + (int)SplatterVaultAllocator.MaxReadyDeadlineWait.TotalSeconds;

		var poll = await allocator.Poll(_executionContextMock.Object, MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-301)));
		Assert.That(poll.Status, Is.EqualTo(PollStatus.Pending), "the next read decides");
		Assert.That(_handler.Requests.Any(r => r.Method != HttpMethod.Get), Is.False);

		poll = await allocator.Poll(_executionContextMock.Object, MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-cap - 1)));
		Assert.That(poll.Status, Is.EqualTo(PollStatus.Error));
		Assert.That(Count(HttpMethod.Post, "/rest/credits/sessions/981/stop"), Is.EqualTo(1));
	}

	[Test]
	public async Task PollStillHandsOutAServerThatBecameReadyAtTheDeadline()
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: true,
			host: "203.0.113.42", port: 8100));

		var poll = await CreateAllocator().Poll(_executionContextMock.Object,
			MakePollRequest(981L, _clock.GetUtcNow().AddSeconds(-301)));

		Assert.That(poll.Status, Is.EqualTo(PollStatus.Allocated));
		Assert.That(_handler.Requests.Any(r => r.Method != HttpMethod.Get), Is.False);
	}

	// ── Poll: request shapes ──────────────────────────────────────────

	[Test]
	public async Task PollReadsSessionIdInEveryShape()
	{
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Pending"));
		using var document = System.Text.Json.JsonDocument.Parse("""{"n":981,"s":"981","d":981.0}""");

		var shapes = new object[]
		{
			981L, 981, "981", new JValue(981L), 981.0,
			document.RootElement.GetProperty("n").Clone(),
			document.RootElement.GetProperty("s").Clone(),
			document.RootElement.GetProperty("d").Clone(),
		};
		foreach (var id in shapes)
		{
			var poll = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(id));
			Assert.That(poll.Status, Is.EqualTo(PollStatus.Pending), $"sessionId as {id.GetType().Name} {id}");
		}
		Assert.That(_handler.Requests, Has.Count.EqualTo(shapes.Length));
	}

	[Test]
	public async Task PollFailsWithoutSessionId()
	{
		using var document = System.Text.Json.JsonDocument.Parse("""{"o":{"id":981},"b":true,"z":0}""");
		var requests = new PollRequest?[]
		{
			null,
			new("match-1234", null!, DateTimeOffset.UtcNow),
			new("match-1234", new Dictionary<string, object>(), DateTimeOffset.UtcNow),
			new(null!, new Dictionary<string, object> { { "sessionId", document.RootElement.GetProperty("o").Clone() } }, DateTimeOffset.UtcNow),
			new("match-1234", new Dictionary<string, object> { { "sessionId", document.RootElement.GetProperty("b").Clone() } }, DateTimeOffset.UtcNow),
			new("match-1234", new Dictionary<string, object> { { "sessionId", document.RootElement.GetProperty("z").Clone() } }, DateTimeOffset.UtcNow),
		};

		foreach (var request in requests)
		{
			var poll = await CreateAllocator().Poll(_executionContextMock.Object, request!);
			Assert.That(poll.Status, Is.EqualTo(PollStatus.Error));
			Assert.That(poll.Message, Does.Contain("sessionId"));
		}
		Assert.That(_handler.Requests, Is.Empty);
	}

	// ── The API key never leaks ───────────────────────────────────────

	[Test]
	public async Task SecretNeverAppearsInMessagesOrLogs()
	{
		var messages = new List<string?>();
		var echo = JsonConvert.SerializeObject(new { name = "UNAUTHORIZED", message = $"Invalid API key {ApiKey}", status = 401 });

		// Refused create whose message echoes the key.
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Unauthorized, echo);
		messages.Add((await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest())).Message);

		// Lost create, then a refused list that echoes the key.
		_handler.Throw(HttpMethod.Post, CreatePath, new TaskCanceledException());
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.Forbidden, echo);
		messages.Add((await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest())).Message);

		// An exception whose message carries the key.
		_handler.Throw(HttpMethod.Post, CreatePath, new InvalidOperationException($"boom {ApiKey}"));
		messages.Add((await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest())).Message);

		// Twice refused create (retry path) that echoes the key.
		_handler.On(HttpMethod.Get, ListPath, HttpStatusCode.OK, "[]");
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.TooManyRequests, echo);
		messages.Add((await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest())).Message);

		// Refused poll, a plain-text body with the key, a session whose stop reason echoes it, and expired polls whose
		// stop and delete are refused with the key.
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.Unauthorized, $"bad key {ApiKey}");
		messages.Add((await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L))).Message);
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Not Active", stopReason: $"CRASH {ApiKey}"));
		messages.Add((await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L))).Message);
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Pending"));
		_handler.On(HttpMethod.Delete, "/rest/subscriptions/sessions/981", HttpStatusCode.BadRequest, echo);
		messages.Add((await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L, _clock.GetUtcNow().AddHours(-1)))).Message);
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", host: "203.0.113.42", port: 8100));
		_handler.On(HttpMethod.Post, "/rest/credits/sessions/981/stop", HttpStatusCode.BadRequest, echo);
		messages.Add((await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L, _clock.GetUtcNow().AddHours(-1)))).Message);

		// A successful round trip, so the success logs are covered too.
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());
		messages.Add((await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest())).Message);
		_handler.On(HttpMethod.Get, "/rest/game-sessions/981", HttpStatusCode.OK, SessionJson(status: "Active", ready: true, host: "203.0.113.42", port: 8100));
		var allocated = await CreateAllocator().Poll(_executionContextMock.Object, MakePollRequest(981L));
		messages.Add(allocated.Message);
		messages.Add(JsonConvert.SerializeObject(allocated.AssignmentData));

		Assert.That(messages.Take(8), Has.All.Not.Null);
		foreach (var message in messages.Where(m => m != null))
			Assert.That(message, Does.Not.Contain(ApiKey));
		Assert.That(AllLogText(), Is.Not.Empty);
		foreach (var line in AllLogText())
			Assert.That(line, Does.Not.Contain(ApiKey));
	}

	[TestCase(285, false, TestName = "Redaction: plain body, key straddles the 300-character cut")]
	[TestCase(298, false, TestName = "Redaction: plain body, key starts just before the cut")]
	[TestCase(285, true, TestName = "Redaction: PlatformError message, key straddles the cut")]
	public async Task NoPartOfTheKeySurvivesTheCut(int padding, bool asPlatformError)
	{
		var text = new string('x', padding) + ApiKey + " and more text after it";
		var body = asPlatformError ? JsonConvert.SerializeObject(new { name = "UNAUTHORIZED", message = text, status = 401 }) : text;
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Unauthorized, body);

		var allocation = await CreateAllocator().Allocate(_executionContextMock.Object, MakeAllocateRequest());

		Assert.That(allocation.Status, Is.EqualTo(AllocateStatus.Error));
		var everything = new[] { allocation.Message! }.Concat(AllLogText()).ToList();
		foreach (var line in everything)
		{
			for (int length = 4; length <= ApiKey.Length; length++)
				Assert.That(line, Does.Not.Contain(ApiKey.Substring(0, length)), $"a {length}-character key prefix leaked");
		}
	}

	// ── Wiring ────────────────────────────────────────────────────────

	[Test]
	public void HttpClientFactoryUsesTimeoutAndNoDefaultCredentials()
	{
		using var client = new SplatterVaultHttpClientFactory().Create(TimeSpan.FromSeconds(10));

		Assert.That(client.Timeout, Is.EqualTo(TimeSpan.FromSeconds(10)));
		Assert.That(client.DefaultRequestHeaders, Is.Empty, "the key goes on each request, never on the shared client");
	}

	[Test]
	public async Task AllocatorAsksForTheConfiguredTimeout()
	{
		_handler.On(HttpMethod.Post, CreatePath, HttpStatusCode.Created, SessionJson());

		await CreateAllocator(Config(c => c.RequestTimeoutSeconds = 8)).Allocate(_executionContextMock.Object, MakeAllocateRequest());

		_httpClientFactoryMock.Verify(f => f.Create(TimeSpan.FromSeconds(8)), Times.Once);
	}

	[Test]
	public void ModuleConfigSetupResolvesTheAllocatorInAScope()
	{
		var config = new FakeCloudCodeConfig();
		new ModuleConfig().Setup(config);
		// Cloud Code supplies the logger.
		config.Dependencies.AddSingleton<ILogger<SplatterVaultAllocator>>(new FakeLogger<SplatterVaultAllocator>());

		using var provider = config.Dependencies.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
		using var scope = provider.CreateScope();
		var allocator = ActivatorUtilities.CreateInstance<SplatterVaultAllocator>(scope.ServiceProvider);

		Assert.That(allocator, Is.Not.Null);
		var settings = scope.ServiceProvider.GetRequiredService<SplatterVaultAllocatorConfig>();
		Assert.That(settings.GameKey, Is.EqualTo(SplatterVaultAllocatorConfig.GameKeyPlaceholder));
		Assert.That(settings.AllowReadyDeadlineFallback, Is.False);
		Assert.That(settings.PreferIpAddress, Is.True);
		Assert.That(settings.RequireSecureUrl, Is.False);
		Assert.That(scope.ServiceProvider.GetRequiredService<ISplatterVaultHttpClientFactory>(), Is.InstanceOf<SplatterVaultHttpClientFactory>());
	}

	// ── Test doubles ──────────────────────────────────────────────────

	private static HttpResponseMessage Json(HttpStatusCode status, string body, int? retryAfterSeconds = null)
	{
		var response = new HttpResponseMessage(status)
		{
			Content = new StringContent(body, Encoding.UTF8, body.TrimStart().StartsWith('<') ? "text/html" : "application/json"),
		};
		if (retryAfterSeconds != null)
			response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds.Value));
		return response;
	}

	/// <summary>A typed player model, as Unity.Services.Matchmaker.Model.Player (Id, CustomData).</summary>
	private sealed class TypedPlayer
	{
		public string? Id { get; set; }
		public object? CustomData { get; set; }
	}

	private sealed class FakeCloudCodeConfig : ICloudCodeConfig
	{
		public string GetString(string key, string defaultValue) => defaultValue;
		public IServiceCollection Dependencies { get; } = new ServiceCollection();
	}

	/// <summary>A clock that moves only when told to; starts at the real time so relative test times line up.</summary>
	private sealed class FakeClock : TimeProvider
	{
		private DateTimeOffset _now = DateTimeOffset.UtcNow;
		private long _ticks;

		public override DateTimeOffset GetUtcNow() => _now;
		public override long GetTimestamp() => _ticks;
		public override long TimestampFrequency => TimeSpan.TicksPerSecond;

		public void Advance(TimeSpan by)
		{
			_now += by;
			_ticks += by.Ticks;
		}
	}

	private sealed record RecordedRequest(HttpMethod Method, string Url, string Path, string? ApiKey, bool HasAuthorization, string? ContentType, string? Body);

	/// <summary>
	/// Answers by method and path and records every request. One-shot answers (<see cref="Once"/>) go first, in order;
	/// then the last rule set with <see cref="On(HttpMethod,string,HttpStatusCode,string,int?)"/> or <see cref="Throw"/>.
	/// </summary>
	private sealed class FakeHandler : HttpMessageHandler
	{
		private readonly Dictionary<(HttpMethod, string), Func<HttpResponseMessage>> _rules = new();
		private readonly Dictionary<(HttpMethod, string), Queue<Func<HttpResponseMessage>>> _once = new();

		public List<RecordedRequest> Requests { get; } = new();

		public void On(HttpMethod method, string path, HttpStatusCode status, string body, int? retryAfterSeconds = null) =>
			_rules[(method, path)] = () => Json(status, body, retryAfterSeconds);

		public void On(HttpMethod method, string path, Func<HttpResponseMessage> respond) =>
			_rules[(method, path)] = respond;

		public void Once(HttpMethod method, string path, HttpStatusCode status, string body, int? retryAfterSeconds = null)
		{
			if (!_once.TryGetValue((method, path), out var queue))
				_once[(method, path)] = queue = new Queue<Func<HttpResponseMessage>>();
			queue.Enqueue(() => Json(status, body, retryAfterSeconds));
		}

		public void Throw(HttpMethod method, string path, Exception exception) =>
			_rules[(method, path)] = () => throw exception;

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var uri = request.RequestUri!;
			Requests.Add(new RecordedRequest(
				request.Method,
				uri.ToString(),
				uri.AbsolutePath,
				request.Headers.TryGetValues("X-API-Key", out var keys) ? keys.Single() : null,
				request.Headers.Authorization != null,
				request.Content?.Headers.ContentType?.MediaType,
				request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

			var key = (request.Method, uri.AbsolutePath);
			if (_once.TryGetValue(key, out var queue) && queue.Count > 0)
				return queue.Dequeue()();
			if (_rules.TryGetValue(key, out var respond))
				return respond();
			return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"no fake rule"}""") };
		}
	}
}
