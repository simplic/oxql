using MongoDB.Bson;
using OxQL.IntegrationTests.Fixtures;
using OxQL.IntegrationTests.Fleet;
using OxQL.IntegrationTests.Harness;
using Xunit;

namespace OxQL.IntegrationTests.Suites.Dynamic;

/// <summary>
/// A private fleet whose conformance service has dynamic entities: the corpus of that service for its
/// static entities, the rows of <see cref="KpiCorpus"/> for the dynamic ones, and the source a case
/// changes. Organisations A and B hold the designed, read-only sets; a case that changes a set does so
/// under an organisation of its own (<see cref="OrganisationAsync"/>).
/// </summary>
public sealed class DynamicFleet : IAsyncLifetime
{
    private CorpusFleet? fleet;

    public LabDynamicSource Source { get; } = new();

    public CorpusFleet Fleet => fleet ?? throw new InvalidOperationException("The fleet is not started.");

    public async Task InitializeAsync() =>
        fleet = await CorpusFleet.CreateAsync("dynamic", [LabService.Conformance], async lab =>
        {
            // Before the first host starts: a host registers its source once.
            lab.Dynamic[LabService.Conformance.Key] = Source;
            Source.Define(Org.A.Id(), KpiCorpus.TypesA, KpiCorpus.StorageA);
            Source.Define(Org.B.Id(), KpiCorpus.TypesB, KpiCorpus.StorageB);

            var database = await lab.DatabaseAsync(LabService.Conformance);

            // Both organisations' rows in one collection: the scope alone keeps them apart.
            await database.GetCollection<BsonDocument>(KpiCorpus.KpiCollection)
                .InsertManyAsync(KpiCorpus.A.Concat(KpiCorpus.B).Select(KpiCorpus.Document));
            await database.GetCollection<BsonDocument>(KpiCorpus.WeeklyCollection)
                .InsertManyAsync(KpiCorpus.WeeklyA.Select(KpiCorpus.WeeklyDocument));
        });

    public async Task DisposeAsync()
    {
        if (fleet is not null)
            await fleet.DisposeAsync();
    }

    /// <summary>The conformance service as one of the two designed organisations.</summary>
    public LabClient Client(Org org = Org.A, int? contract = 2) => Fleet.Client(LabService.Conformance, org, contract);

    /// <summary>
    /// An organisation of the case's own with A's first <paramref name="rows"/> rows in a collection of its
    /// own, and no set yet: the case defines, changes and removes it.
    /// </summary>
    public async Task<(Guid Organisation, string Collection, LabClient Client)> OrganisationAsync(int rows = 12)
    {
        var organisation = Guid.NewGuid();
        var collection = $"dyn_case_{organisation:N}";
        var database = await Fleet.Fleet.DatabaseAsync(LabService.Conformance);

        await database.GetCollection<BsonDocument>(collection)
            .InsertManyAsync(KpiCorpus.A.Take(rows).Select(row => KpiCorpus.Document(row, organisation)));

        return (organisation, collection, Client().As(organisation));
    }
}
