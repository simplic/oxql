using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using OxQL.AspNetCore;
using OxQL.Core;
using OxQL.Core.Engine;
using OxQL.Mongo;
using OxQL.Model.Addon;

namespace OxQL.IntegrationTests.Fleet;

/// <summary>
/// One lab service running in process: a <see cref="WebApplication"/> on a test server that
/// registers the engine the way a real service does (options from the <c>OxQL</c> section,
/// the MongoDB engine over the service's own database, the controller, the scope provider,
/// the addon source and the remote client), with test implementations of the four seams.
/// </summary>
public sealed class FleetHost : IAsyncDisposable
{
    private readonly WebApplication app;

    private FleetHost(LabService service, string variant, IMongoDatabase database, WebApplication app, LogCapture logs)
    {
        Service = service;
        Variant = variant;
        Database = database;
        Logs = logs;
        this.app = app;
        Server = app.GetTestServer();
    }

    public LabService Service { get; }

    /// <summary>The variant key; empty for the service's standard host.</summary>
    public string Variant { get; }

    /// <summary>The service's database, shared by the standard host and its variants.</summary>
    public IMongoDatabase Database { get; }

    public TestServer Server { get; }

    public LogCapture Logs { get; }

    public IServiceProvider Services => app.Services;

    /// <summary>The harness's own key of a variant that buffers every request body ahead of MVC: <c>rewound</c>, <c>end</c> or <c>unread</c>.</summary>
    public const string BufferBodyKey = "Lab:BufferBody";

    // The time bounds of the fleet's hosts. A host's defaults are bounds for a service under real
    // traffic; here they are upper bounds the suites never reach, so that a count, an owner call or an
    // explain answers the same on a loaded runner as on an idle one. The cases about a bound set a
    // small one on a variant of their own; the published defaults are held by a host that sets nothing.

    /// <summary><c>OxQL:Execution:MaxTimeMs</c> of the fleet's hosts: the ceiling the engine clamps it to.</summary>
    public const int MaxTimeMs = OxQL.Core.Models.ExecutionOptions.MaxTimeCeilingMs;

    /// <summary><c>OxQL:Execution:ResolveTimeoutMs</c> of the fleet's hosts.</summary>
    public const int ResolveTimeoutMs = 30_000;

    /// <summary><c>OxQL:Execution:ChainTimeoutMs</c> of the fleet's hosts.</summary>
    public const int ChainTimeoutMs = 30_000;

    /// <summary><c>OxQL:Count:BudgetMs</c> of the fleet's hosts.</summary>
    public const int CountBudgetMs = 30_000;

    /// <summary><c>OxQL:Count:MaxBudgetMs</c> of the fleet's hosts.</summary>
    public const int CountMaxBudgetMs = 60_000;

    /// <summary><c>OxQL:Explain:TimeoutMs</c> of the fleet's hosts.</summary>
    public const int ExplainTimeoutMs = 60_000;

    /// <summary><c>OxQL:Explain:RemoteTimeoutMs</c> of the fleet's hosts.</summary>
    public const int ExplainRemoteTimeoutMs = 60_000;
    /// <summary>
    /// Starts a host. <paramref name="configuration"/> is layered over the host's defaults, so a
    /// variant names only the keys it changes (<c>OxQL:Limits:MaxPageSize</c> and the like).
    /// </summary>
    internal static async Task<FleetHost> StartAsync(
        LabFleet fleet,
        LabService service,
        string variant,
        IMongoClient client,
        string databaseName,
        IReadOnlyDictionary<string, string?>? configuration)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            // Development is one of the strict environments: a declared remote reference into a
            // service the host does not know stops it, as it stops a real service.
            EnvironmentName = "Development",
            ApplicationName = typeof(FleetHost).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.WebHost.UseTestServer();
        builder.Configuration.Sources.Clear();
        // A variant's keys replace the defaults of the same name.
        var settings = new Dictionary<string, string?>(Defaults(fleet), StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in fleet.Configuration)
            settings[key] = value;

        foreach (var (key, value) in configuration ?? new Dictionary<string, string?>())
            settings[key] = value;

        builder.Configuration.AddInMemoryCollection(settings);

        var logs = new LogCapture();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);

        var services = builder.Services;
        var database = client.GetDatabase(databaseName);

        // Registered before the core, so the engine's empty default does not win.
        services.AddScoped<IAddonDefinitionSource>(_ => new TestAddonSource(database));
        services.AddOxQLCore(builder.Configuration.GetSection("OxQL"));

        // The base package hands the engine the model its schema build made; here it is the
        // service's own entities, built once per run and shared by the service's variants.
        services.AddSingleton<IEntityModelProvider>(new LazyEntityModelProvider(() => service.Model));
        services.AddSingleton(client);

        // A fleet that holds its aggregates in waves registers the runner itself; the engine's own is the default.
        if (fleet.Waves is { } waves)
            services.AddSingleton<IAggregateRunner>(new WaveRunner(new MongoAggregateRunner(client, databaseName), fleet, waves, service.Key));

        services.AddOxQLMongo(options =>
        {
            options.DatabaseName = databaseName;
            options.IncludeErrorDetails = true;
        });

        services.AddOxQLAspNetCore(options => options.ContinuousIntegration = false);
        services.AddOxQLScope<TestScopeProvider>();

        // A service with dynamic entities registers its source as a host does; the source is the fleet's, shared by the service's variants.
        if (fleet.Dynamic.TryGetValue(service.Key, out var dynamic))
            services.AddOxQLDynamicEntities(service.Key, LabFleet.DynamicPrefix, _ => dynamic);
        services.AddSingleton(fleet);
        services.AddSingleton<IRemoteQueryClient, InMemoryRemoteClient>();

        var app = builder.Build();

        // A variant whose own middleware buffers every body ahead of MVC, as a host's base package may:
        // read to the end and set back ("rewound"), read to the end and left there ("end"), or not read ("unread").
        if (settings.GetValueOrDefault(BufferBodyKey) is { Length: > 0 } buffered)
            app.Use(async (context, next) =>
            {
                Microsoft.AspNetCore.Http.HttpRequestRewindExtensions.EnableBuffering(context.Request);

                if (buffered != "unread")
                    await context.Request.Body.CopyToAsync(Stream.Null);

                if (buffered == "rewound")
                    context.Request.Body.Position = 0;

                await next(context);
            });

        app.MapControllers();
        await app.StartAsync();

        return new FleetHost(service, variant, database, app, logs);
    }

    private static IEnumerable<KeyValuePair<string, string?>> Defaults(LabFleet fleet) =>
    [
        new("OxQL:Cursor:SigningKey", fleet.SigningKey),
        // LEGACY(compat.v1): the suites' contract 1 cases hold the compatibility rewrite (the published 2.0 behaviour of
        // contract 1), so a fleet's hosts answer contract 1 by the rewrite first. What a host that sets nothing answers,
        // every contract 1 request on the legacy pipeline, is held by Suites/Legacy, whose fleet leaves the key unset.
        // Remove the entry with the legacy pipeline: the rewrite is then the only path.
        .. fleet.Contract1AsShipped ? Array.Empty<KeyValuePair<string, string?>>() : [new KeyValuePair<string, string?>("OxQL:Compat:Legacy:Always", "false")],
        // The suites explain in bursts as one user; the limits of explain have tests of their own.
        new("OxQL:Explain:RatePerMinute", "600000"),
        new("OxQL:Explain:RateBurst", "100000"),
        new("OxQL:Explain:OwnerRatePerMinute", "600000"),
        new("OxQL:Explain:OwnerRateBurst", "100000"),
        new("OxQL:Explain:MaxConcurrentPerUser", "1000"),
        new("OxQL:Explain:MaxConcurrentPerHost", "1000"),
        // The suites drive one owner through a failure and back within a case, and read what each call
        // makes of it. What a host remembers of an owner that failed has tests of its own, on a variant
        // that sets the time (RemoteChaosTests, the M cases).
        new("OxQL:Cache:OwnerUnavailableTtlSeconds", "0"),
        // The time bounds, as upper bounds the suites never reach (see MaxTimeMs).
        new("OxQL:Execution:MaxTimeMs", Text(MaxTimeMs)),
        new("OxQL:Execution:ResolveTimeoutMs", Text(ResolveTimeoutMs)),
        new("OxQL:Execution:ChainTimeoutMs", Text(ChainTimeoutMs)),
        new("OxQL:Count:BudgetMs", Text(CountBudgetMs)),
        new("OxQL:Count:MaxBudgetMs", Text(CountMaxBudgetMs)),
        new("OxQL:Explain:TimeoutMs", Text(ExplainTimeoutMs)),
        new("OxQL:Explain:RemoteTimeoutMs", Text(ExplainRemoteTimeoutMs)),
    ];

    private static string Text(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A client for one organisation (organisation A when null) under the given contract; an anonymous client sends no identity.</summary>
    public HttpClient Client(Guid? organisation = default, int contract = 2, bool anonymous = false)
    {
        var client = Server.CreateClient();

        client.DefaultRequestHeaders.Add(LabIdentity.ContractHeader, contract.ToString());

        if (!anonymous)
        {
            client.DefaultRequestHeaders.Add(LabIdentity.OrganisationHeader, (organisation ?? LabIdentity.OrganisationA).ToString());
            client.DefaultRequestHeaders.Add(LabIdentity.UserHeader, LabIdentity.User.ToString());
        }

        return client;
    }

    /// <summary>Posts a query body (the whole request JSON) to <c>/OxQL/query</c> as <paramref name="organisation"/>.</summary>
    public async Task<FleetResponse> QueryAsync(string body, Guid? organisation = default)
    {
        using var client = Client(organisation);
        using var content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        using var response = await client.PostAsync("OxQL/query", content);
        var text = await response.Content.ReadAsStringAsync();

        return new FleetResponse(response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text), text);
    }

    public async ValueTask DisposeAsync() => await app.DisposeAsync();

    public override string ToString() => Variant.Length == 0 ? Service.Key : $"{Service.Key}#{Variant}";
}

/// <summary>
/// The engine's runner with every aggregate held until its wave is in flight (<see cref="AggregateWaves"/>),
/// and recorded with its start and end (<see cref="LabFleet.Aggregates"/>). A local server answers in
/// well under a millisecond, which hides what a hosted one makes plain: aggregates sent one after
/// another add up, aggregates sent together do not.
/// </summary>
internal sealed class WaveRunner(IAggregateRunner inner, LabFleet fleet, AggregateWaves waves, string service) : IAggregateRunner
{
    public async Task<IReadOnlyList<MongoDB.Bson.BsonDocument>> AggregateAsync(OxQL.Model.EntityDef entity, IReadOnlyList<MongoDB.Bson.BsonDocument> stages, AggregateRunOptions options, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        try
        {
            await waves.EnterAsync(service, cancellationToken);

            return await inner.AggregateAsync(entity, stages, options, cancellationToken);
        }
        finally
        {
            fleet.Aggregates.Enqueue((service, entity.Id, started, System.Diagnostics.Stopwatch.GetTimestamp()));
        }
    }
}

/// <summary>
/// The waves a case expects the aggregates of each service in, by service: an aggregate is held until as
/// many aggregates of its service as its wave holds have been sent, and then the wave goes on together.
/// The aggregates of one wave are so in flight together, and an aggregate sent only once an earlier one
/// has answered starts after that one ended. A service without waves, or whose waves are spent, is not held.
/// <para>
/// A wave that does not fill, because the engine sends its aggregates one after another, goes on after
/// <see cref="Ceiling"/>, an upper bound a wave that fills never reaches, and is counted in
/// <see cref="Overdue"/>: the case then fails on what it asserts instead of waiting for ever.
/// </para>
/// </summary>
public sealed class AggregateWaves(IReadOnlyDictionary<string, int[]> waves)
{
    public static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(30);

    private readonly object gate = new();
    private readonly Dictionary<string, Queue<int>> planned = waves.ToDictionary(pair => pair.Key, pair => new Queue<int>(pair.Value), StringComparer.Ordinal);
    private readonly Dictionary<string, List<TaskCompletionSource>> open = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> sizes = new(StringComparer.Ordinal);
    private int overdue;

    /// <summary>The aggregates that went on after <see cref="Ceiling"/> because their wave did not fill.</summary>
    public int Overdue => Volatile.Read(ref overdue);

    /// <summary>How many waves of each service have not gone on yet: none once every wave of the case has.</summary>
    public IReadOnlyDictionary<string, int> Unfilled
    {
        get
        {
            lock (gate)
                return planned.ToDictionary(pair => pair.Key, pair => pair.Value.Count + (open.ContainsKey(pair.Key) ? 1 : 0), StringComparer.Ordinal)
                    .Where(pair => pair.Value > 0).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        }
    }

    /// <summary>Holds an aggregate of <paramref name="service"/> until its wave is in flight.</summary>
    public async Task EnterAsync(string service, CancellationToken cancellationToken)
    {
        TaskCompletionSource held;

        lock (gate)
        {
            if (!open.TryGetValue(service, out var wave))
            {
                if (!planned.TryGetValue(service, out var waiting) || waiting.Count == 0)
                    return;

                sizes[service] = waiting.Dequeue();
                open[service] = wave = [];
            }

            held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wave.Add(held);

            if (wave.Count >= sizes[service])
            {
                open.Remove(service);

                foreach (var member in wave)
                    member.TrySetResult();
            }
        }

        try
        {
            await held.Task.WaitAsync(Ceiling, cancellationToken);
        }
        catch (TimeoutException)
        {
            Interlocked.Increment(ref overdue);
        }
    }
}

/// <summary>A host's answer: the status, the parsed body and the raw text for failure messages.</summary>
public sealed record FleetResponse(HttpStatusCode Status, JsonNode? Body, string Text)
{
    /// <summary>The <c>items</c> of a success body.</summary>
    public JsonArray Items => Body?["items"]?.AsArray() ?? throw new InvalidOperationException($"The answer carries no items ({(int)Status}): {Text}");

    public override string ToString() => $"{(int)Status} {Text}";
}

/// <summary>Keeps every log line a host writes, with its category.</summary>
public sealed class LogCapture : ILoggerProvider
{
    public ConcurrentQueue<(string Category, LogLevel Level, string Message)> Entries { get; } = new();

    /// <summary>The exceptions the host logged as errors, each with its line: what stands behind an answer that only names a correlation id.</summary>
    public ConcurrentQueue<(string Message, string Exception)> Faults { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Entries, Faults);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, ConcurrentQueue<(string, LogLevel, string)> entries, ConcurrentQueue<(string, string)> faults) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);

            entries.Enqueue((category, logLevel, message));

            if (exception is not null && logLevel >= LogLevel.Error)
                faults.Enqueue((message, Chain(exception)));
        }

        /// <summary>An exception and what caused it, each as its type and message, outermost first.</summary>
        private static string Chain(Exception exception)
        {
            var parts = new List<string>();

            for (var current = exception; current is not null && parts.Count < 6; current = current.InnerException)
                parts.Add($"{current.GetType().Name}: {current.Message}");

            return string.Join(" <- ", parts);
        }
    }
}
