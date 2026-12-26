using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.Core;
using LagoVista.Core.Models;
using LagoVista.Core.Validation;
using LagoVista.IoT.Web.Common.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.IoT.Web.Common.Controllers
{
    public sealed class CollectionReplicationManifest : IApplicationDataETagRecord
    {
        public NormalizedId32 Id { get; set; }
        public EntityHeader Organization { get; set; }
        public UtcTimestamp CreationDate { get; set; }
        public UtcTimestamp LastUpdatedDate { get; set; }
        public string ETag { get; set; }
        public string CollectionName { get; set; }
        public bool Enabled { get; set; }
        public string[] RecordIds { get; set; } = Array.Empty<string>();
        public string[] ExcludedFields { get; set; } = Array.Empty<string>();
        public DateTime? LastSyncDate { get; set; }
        public DateTime? LastSyncAttemptDate { get; set; }
        public DateTime? LastFullReconciliationDate { get; set; }

        public ApplicationDataReplicationManifest Scope() => new ApplicationDataReplicationManifest
        {
            CollectionName = CollectionName, Enabled = Enabled, RecordIds = RecordIds, ExcludedFields = ExcludedFields
        };
    }

    public sealed class ReplicationSettingsInput
    {
        public string CollectionName { get; set; }
        public bool Enabled { get; set; }
        public string[] RecordIds { get; set; }
        public string[] ExcludedFields { get; set; }
        public string ExpectedVersion { get; set; }
        public bool ResetLastSyncDate { get; set; }
    }

    public sealed class ReplicationPreviewInput
    {
        public string CollectionName { get; set; }
        // Explicit complete DEV fixture. An empty array simulates an empty destination.
        public string[] DestinationJson { get; set; }
    }

    public sealed class DestinationPreviewInput
    {
        public string CollectionName { get; set; }
        public string[] FullSourceJson { get; set; }
        public int? SourceInventoryCount { get; set; }
    }

    public sealed class ReplicationPreview
    {
        public string Destination { get; set; } = "Supplied DEV snapshot";
        public ApplicationDataReplicationResult Comparison { get; set; }
        public string[] PotentialConflicts { get; set; }
    }

    [Authorize, SystemAdmin, ApiController]
    [Route("api/sysadmin/collection-replication")]
    public sealed class CollectionReplicationController : ControllerBase
    {
        // DEV commissioning only. These stable manifest IDs are independent of individual document IDs.
        private const string Owner = "C8AD4589F26842E7A1AEFBAEFC979C9B";
        private static readonly Dictionary<string,string> Approved = new Dictionary<string,string>(StringComparer.Ordinal)
        {
            ["RegistryModelRecord"] = "B04E555AFCC84DD2A759B99E8C91DC64",
            ["InstitutionalGlossaryTerm"] = "CCC48F7449264F4188F0A17C405A725B"
        };
        private readonly IApplicationDataStore _store;
        private readonly IWebHostEnvironment _environment;
        private readonly IApplicationDataStorageSettings _settings;
        private readonly IMongoStorageClientFactory _factory;
        public CollectionReplicationController(IApplicationDataStore store, IWebHostEnvironment environment,
            IApplicationDataStorageSettings settings, IMongoStorageClientFactory factory)
        {
            _store = store;
            _environment = environment;
            _settings = settings;
            _factory = factory;
        }

        private bool Dev => String.Equals(_environment.EnvironmentName, "DEV", StringComparison.OrdinalIgnoreCase)
            || String.Equals(_environment.EnvironmentName, "Development", StringComparison.OrdinalIgnoreCase);
        private bool Allowed(string collection) => Dev && collection != null && Approved.ContainsKey(collection);
        private Task<CollectionReplicationManifest> Load(string collection, CancellationToken ct) =>
            _store.GetAsync<CollectionReplicationManifest>(new StorageKey(Approved[collection], Owner), ct);

        [McpEndpoint("replication-manifest-list", FamilyId="sys", DevOnly=true, Description="List saved DEV ApplicationData manifests and sync status.")]
        [HttpGet("manifests")]
        public async Task<InvokeResult<List<CollectionReplicationManifest>>> ListAsync(CancellationToken ct = default)
        {
            if (!Dev) return InvokeResult<List<CollectionReplicationManifest>>.FromError("DEV only.");
            var items = new List<CollectionReplicationManifest>();
            foreach (var name in Approved.Keys)
            {
                var item = await Load(name, ct);
                if (item != null) items.Add(item);
            }
            return InvokeResult<List<CollectionReplicationManifest>>.Create(items);
        }

        [McpEndpoint("replication-manifest-save", FamilyId="sys", DevOnly=true, Description="Save DEV manifest for RegistryModelRecord or InstitutionalGlossaryTerm. Supply explicit recordIds (empty for all scoped records), excludedFields and enabled. Updates require expectedVersion from ETag. ResetLastSyncDate forces full resync. No data replication.")]
        [HttpPost("manifests")]
        public async Task<InvokeResult<CollectionReplicationManifest>> SaveAsync([FromBody] ReplicationSettingsInput input, CancellationToken ct = default)
        {
            if (!Allowed(input?.CollectionName) || input.RecordIds == null || input.ExcludedFields == null ||
                input.RecordIds.Any(String.IsNullOrWhiteSpace) || input.ExcludedFields.Any(field =>
                    String.IsNullOrWhiteSpace(field) || field.Contains('.') || field.StartsWith("$") ||
                    field == "_id" || field == "Organization" || field == "LastUpdatedDate"))
                return InvokeResult<CollectionReplicationManifest>.FromError("Check approved DEV collection, explicit IDs and top-level exclusions.");
            var current = await Load(input.CollectionName, ct);
            if (current == null ? !String.IsNullOrEmpty(input.ExpectedVersion) :
                String.IsNullOrEmpty(input.ExpectedVersion) || current.ETag != input.ExpectedVersion)
                return InvokeResult<CollectionReplicationManifest>.FromError("Manifest version changed. Reload before saving.");
            var item = current ?? new CollectionReplicationManifest
            {
                Id = NormalizedId32.Parse(Approved[input.CollectionName]),
                Organization = EntityHeader.Create(Owner, "Software Logistics"), CollectionName = input.CollectionName
            };
            if (input.ResetLastSyncDate || !item.RecordIds.ToHashSet().SetEquals(input.RecordIds) ||
                !item.ExcludedFields.ToHashSet().SetEquals(input.ExcludedFields))
                item.LastSyncDate = null;
            item.Enabled = input.Enabled;
            item.RecordIds = input.RecordIds;
            item.ExcludedFields = input.ExcludedFields;
            if (current == null) await _store.InsertAsync(item, ct);
            else await _store.UpdateAsync(item, ct);
            return InvokeResult<CollectionReplicationManifest>.Create(item);
        }

        private IMongoDatabase Database() => _factory.GetDatabase(_settings.BuildConnectionString(), _settings.DatabaseName);

        [McpEndpoint("replication-source-read", FamilyId="sys", DevOnly=true, Description="Read approved Software Logistics DEV ApplicationData by collection with optional inclusive UTC lastUpdatedDate. Omit for full read. No manifest required.")]
        [HttpGet("source/{collection}")]
        public async Task<InvokeResult<string[]>> ReadAsync([FromRoute] string collection, [FromQuery] DateTimeOffset? lastUpdatedDate = null, CancellationToken ct = default)
        {
            if (!Allowed(collection)) return InvokeResult<string[]>.FromError("Collection unavailable.");
            var rows = await MongoApplicationDataReplication.ReadSourceAsync(Database(), Owner,
                new ApplicationDataReplicationManifest { Enabled = true, CollectionName = collection }, ct);
            var json = new JsonWriterSettings { OutputMode = JsonOutputMode.CanonicalExtendedJson };
            return InvokeResult<string[]>.Create(rows.Where(row => !lastUpdatedDate.HasValue ||
                !Timestamp(row).HasValue || Timestamp(row).Value >= lastUpdatedDate.Value).Select(row => row.ToJson(json)).ToArray());
        }

        [McpEndpoint("replication-source-inventory", FamilyId="sys", DevOnly=true, Description="Full scoped DEV ID and LastUpdatedDate inventory. Never filtered by the sync watermark.")]
        [HttpGet("inventory/{collection}")]
        public async Task<InvokeResult<string[]>> InventoryAsync([FromRoute] string collection, CancellationToken ct = default)
        {
            if (!Allowed(collection)) return InvokeResult<string[]>.FromError("Collection unavailable.");
            var rows = await Database().GetCollection<BsonDocument>(collection)
                .Find(new BsonDocument("Organization.Id", Owner))
                .Project<BsonDocument>(new BsonDocument("_id", 1).Add("LastUpdatedDate", 1)).ToListAsync(ct);
            return InvokeResult<string[]>.Create(rows.Select(row => row.ToJson()).ToArray());
        }

        private static DateTimeOffset? Timestamp(BsonDocument row)
        {
            if (!row.TryGetValue("LastUpdatedDate", out var value)) return null;
            if (value.IsBsonDateTime) return value.ToUniversalTime();
            return value.IsString && DateTimeOffset.TryParse(value.AsString, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
        }

        [McpEndpoint("replication-preview", FamilyId="sys", DevOnly=true, Description="Compare enabled manifest to a complete supplied DEV snapshot (destinationJson array of BSON JSON strings with DEV ownership, [] for empty). No writes or watermark changes. Potential conflicts are a subset of proposed updates.")]
        [HttpPost("preview")]
        public async Task<InvokeResult<ReplicationPreview>> PreviewAsync([FromBody] ReplicationPreviewInput input, CancellationToken ct = default)
        {
            if (!Allowed(input?.CollectionName) || input.DestinationJson == null)
                return InvokeResult<ReplicationPreview>.FromError("Provide an approved collection and explicit destination snapshot.");
            var manifest = await Load(input.CollectionName, ct);
            if (manifest == null || !manifest.Enabled || manifest.CollectionName != input.CollectionName)
                return InvokeResult<ReplicationPreview>.FromError("Enabled matching manifest required.");
            BsonDocument[] destination;
            try { destination = input.DestinationJson.Select(line => BsonDocument.Parse(line ?? "")).ToArray(); }
            catch (Exception ex) when (ex is FormatException || ex is System.IO.EndOfStreamException || ex is ArgumentException)
            { return InvokeResult<ReplicationPreview>.FromError("Invalid destination JSON."); }
            if (destination.Any(row => !row.GetValue("_id", BsonNull.Value).IsString ||
                !row.GetValue("Organization", BsonNull.Value).IsBsonDocument ||
                row["Organization"].AsBsonDocument.GetValue("Id", BsonNull.Value) != Owner) ||
                destination.Select(row => row["_id"]).Distinct().Count() != destination.Length)
                return InvokeResult<ReplicationPreview>.FromError("Expected unique string IDs and DEV Software Logistics ownership.");
            var source = await MongoApplicationDataReplication.ReadSourceAsync(Database(), Owner, manifest.Scope(), ct);
            return InvokeResult<ReplicationPreview>.Create(await CompareAsync(manifest, source, destination, ct));
        }

        [McpEndpoint("replication-destination-preview", FamilyId="sys",
            Description="Read-only full collection comparison. Supply complete DEV replication-source-read JSON strings and the scoped source inventory count. Compares with configured local Software Logistics records, returns only IDs. Never use incremental input.")]
        [HttpPost("destination-preview")]
        public async Task<InvokeResult<ReplicationPreview>> DestinationPreviewAsync([FromBody] DestinationPreviewInput input, CancellationToken ct = default)
        {
            var target = Dev ? Owner : Environment.GetEnvironmentVariable("APTIX_REPLICATION_DESTINATION_ORG_ID");
            if (String.IsNullOrWhiteSpace(target) || !Guid.TryParseExact(target, "N", out var parsed) || parsed == Guid.Empty)
                return InvokeResult<ReplicationPreview>.FromError("A verified destination Software Logistics organization ID must be configured.");
            if (input?.CollectionName == null || !Approved.ContainsKey(input.CollectionName) ||
                input.FullSourceJson == null || input.SourceInventoryCount != input.FullSourceJson.Length)
                return InvokeResult<ReplicationPreview>.FromError("Approved collection and complete DEV export matching the inventory count are required.");
            BsonDocument[] source;
            try { source = input.FullSourceJson.Select(line => BsonDocument.Parse(line ?? "")).ToArray(); }
            catch (Exception ex) when (ex is FormatException || ex is System.IO.EndOfStreamException || ex is ArgumentException)
            { return InvokeResult<ReplicationPreview>.FromError("Invalid source JSON."); }
            if (source.Any(row => !row.GetValue("_id", BsonNull.Value).IsString || String.IsNullOrWhiteSpace(row["_id"].AsString) ||
                !row.GetValue("Organization", BsonNull.Value).IsBsonDocument ||
                row["Organization"].AsBsonDocument.GetValue("Id", BsonNull.Value) != Owner) ||
                source.Select(row => row["_id"]).Distinct().Count() != source.Length)
                return InvokeResult<ReplicationPreview>.FromError("Expected unique IDs and Software Logistics DEV ownership.");
            var scope = new CollectionReplicationManifest { Enabled = true, CollectionName = input.CollectionName };
            var local = await MongoApplicationDataReplication.ReadSourceAsync(Database(), target, scope.Scope(), ct);
            var preview = await CompareAsync(scope, source, local, ct, target);
            preview.Destination = "Local ApplicationData";
            return InvokeResult<ReplicationPreview>.Create(preview);
        }

        [NonAction]
        public static async Task<ReplicationPreview> CompareAsync(CollectionReplicationManifest manifest,
            IReadOnlyList<BsonDocument> source, IReadOnlyList<BsonDocument> destination, CancellationToken ct, string target = Owner)
        {
            // Compare business data across organizations. Normalize headers to avoid treating extra EntityHeader metadata as a change.
            var owner = new BsonDocument("Id", target);
            var snapshots = destination.Select(row => (BsonDocument)row.DeepClone()).ToArray();
            foreach (var row in snapshots)
                if (row["Organization"]["Id"] == target) row["Organization"] = owner;
            var result = await MongoApplicationDataReplication.PreviewSnapshotAsync(manifest.Scope(), source, Owner, snapshots, owner, ct);
            var byId = source.ToDictionary(row => row["_id"].AsString);
            var updates = result.Updated.ToHashSet();
            var conflicts = snapshots.Where(row => updates.Contains(row["_id"].AsString) &&
                !(Timestamp(row) < Timestamp(byId[row["_id"].AsString]))).Select(row => row["_id"].AsString).ToArray();
            return new ReplicationPreview { Comparison = result, PotentialConflicts = conflicts };
        }
    }
}
