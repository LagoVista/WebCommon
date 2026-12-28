using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.Core.Models;
using MongoDB.Bson;
using MongoDB.Driver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.IoT.Web.Common.Controllers
{
    // SampleKind is the scope, not an eligibility restriction on the raw collection.
    public sealed class ProducedArtifactReplicationProvider : ICollectionReplicationProvider, ICollectionReplicationInventoryProvider
    {
        public const string Scope = ProducedArtifactSampleSelection.ScopeName;
        private readonly IMongoCollection<BsonDocument> _documents;

        public ProducedArtifactReplicationProvider(IApplicationDataStorageSettings settings, IMongoStorageClientFactory factory)
        {
            _documents = factory.GetDatabase(settings.BuildConnectionString(), settings.DatabaseName)
                .GetCollection<BsonDocument>(ProducedArtifactSampleSelection.Collection);
        }

        public bool Handles(string scope) => scope == Scope;

        public async Task<string[]> DiscoverAsync(EntityHeader organization, CancellationToken ct)
        {
            var first = await _documents.Find(ProducedArtifactSampleSelection.Scope(organization.Id))
                .Project<BsonDocument>(new BsonDocument("_id", 1)).Limit(1).FirstOrDefaultAsync(ct);
            return first == null ? Array.Empty<string>() : new[] { Scope };
        }

        public Task EnsureIndexAsync(CancellationToken ct) =>
            ProducedArtifactSampleSelection.EnsureIndexAsync(_documents, ct);

        public async Task<ReplicationIdentity[]> InventoryAsync(string scope, EntityHeader organization,
            string[] ids, bool source, CancellationToken ct)
        {
            if (ids!=null && ids.Length==0) return Array.Empty<ReplicationIdentity>();
            var rows=await _documents.Find(ProducedArtifactSampleSelection.Scope(organization.Id,ids))
                .Project<BsonDocument>(ReplicationReconciliation.Projection()).ToListAsync(ct);
            return rows.Select(row=>ReplicationReconciliation.Identity(row,"ProducedArtifact")).ToArray();
        }

        public async Task<IReadOnlyList<BsonDocument>> ReadAsync(string scope, EntityHeader organization, bool source, CancellationToken ct) =>
            await _documents.Find(ProducedArtifactSampleSelection.Scope(organization.Id)).ToListAsync(ct);

        public async Task<IReadOnlyList<BsonDocument>> ReadChangesAsync(string scope, EntityHeader organization,
            DateTimeOffset since, DateTimeOffset until, CancellationToken ct) =>
            await _documents.Find(ProducedArtifactSampleSelection.Changes(organization.Id, since, until)).ToListAsync(ct);

        public async Task<IReadOnlyList<BsonDocument>> ReadIdsAsync(string scope, EntityHeader organization, string[] ids, CancellationToken ct)
        {
            if (ids == null || ids.Length == 0) return Array.Empty<BsonDocument>();
            return await _documents.Find(ProducedArtifactSampleSelection.Scope(organization.Id, ids)).ToListAsync(ct);
        }

        public async Task<int> CountAsync(string scope, EntityHeader organization, CancellationToken ct) =>
            (int)await _documents.CountDocumentsAsync(ProducedArtifactSampleSelection.Scope(organization.Id), cancellationToken: ct);

        public Task ValidateAsync(string scope, EntityHeader organization, IReadOnlyList<BsonDocument> source,
            IReadOnlyList<BsonDocument> destination, CancellationToken ct)
        {
            if (source.Any(row => !ProducedArtifactSampleSelection.IsSample(row)))
                throw new InvalidOperationException("Invalid ProducedArtifact sample payload.");
            return Task.CompletedTask;
        }

        public bool IsRepairOnly(BsonDocument source, BsonDocument destination) => false;

        public Task<ApplicationDataReplicationResult> ApplyAsync(string scope, EntityHeader organization, EntityHeader user,
            IReadOnlyList<BsonDocument> source, IReadOnlyList<BsonDocument> destination,
            ApplicationDataReplicationResult comparison, CancellationToken ct) =>
            DateDrivenReplication.ApplyAsync(scope, _documents, MongoApplicationDataReplication.Scope(organization.Id, null),
                source.Select(row => ProducedArtifactSampleSelection.MapLegacyOwner(row, organization.Id)),
                DateDrivenReplication.Header(organization), DateDrivenReplication.Header(user), ct);
    }
}
