using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.CloudStorage.Storage.StorageProviders;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.Core.Interfaces;
using LagoVista.Core.Models;
using MongoDB.Bson;
using MongoDB.Driver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.IoT.Web.Common.Controllers
{
    // The manifest chooses a platform definition type, not a database, tenant or arbitrary query.
    // Complete source documents are copied; only destination ownership and audit users are mapped.
    public sealed class EntityBaseReplicationProvider : ICollectionReplicationProvider, ICollectionReplicationInventoryProvider
    {
        public const string Prefix = "entity-base:";
        public const string TrackedPrefix = "tracked-entity-base:";
        private const string Collection = DocumentCollectionNameResolver.EntitiesCollectionName;
        private const string ConnectionProviderType = "ConnectionProvider";
        private readonly IMongoDocumentStorageConnectionSettings _settings;
        private readonly IMongoStorageClientFactory _factory;
        private readonly IDocumentCollectionNameResolver _resolver;
        private readonly ICacheProvider _cache;
        private readonly IEntityListCacheInvalidator _lists;
        private readonly TrackedReplicationEntities _tracking;
        private readonly Lazy<Dictionary<string, Type>> _types;

        public EntityBaseReplicationProvider(IMongoDocumentStorageConnectionSettings settings,
            IMongoStorageClientFactory factory, IDocumentCollectionNameResolver resolver,
            ICacheProvider cache = null, IEntityListCacheInvalidator lists = null, TrackedReplicationEntities tracking = null)
        {
            _settings = settings;
            _factory = factory;
            _resolver = resolver;
            _cache = cache;
            _lists = lists;
            _tracking = tracking;
            _types = new Lazy<Dictionary<string, Type>>(() => AppDomain.CurrentDomain.GetAssemblies()
                .SelectMany(Types).Where(t => typeof(EntityBase).IsAssignableFrom(t) && !t.IsAbstract &&
                    _resolver.Resolve(_settings.DatabaseName, t) == Collection)
                .GroupBy(t => t.Name, StringComparer.Ordinal).Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal));
        }

        private static IEnumerable<Type> Types(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null); }
        }

        // Scope is a persisted EntityType discriminator, not a CLR or attribute allowlist.
        // The optional CLR map above is only for cache invalidation.
        public static bool IsTracked(string scope) => scope?.StartsWith(TrackedPrefix, StringComparison.Ordinal) == true;
        private static string ScopePrefix(string scope) => IsTracked(scope) ? TrackedPrefix : Prefix;
        public bool Handles(string scope) => scope != null && scope.StartsWith(ScopePrefix(scope), StringComparison.Ordinal) &&
            !String.IsNullOrWhiteSpace(scope.Substring(ScopePrefix(scope).Length)) && CollectionReplicationController.Eligible(scope);

        private string TypeName(string scope) => Handles(scope) ? scope.Substring(ScopePrefix(scope).Length) :
            throw new InvalidOperationException("Invalid EntityBase scope.");

        private IMongoCollection<BsonDocument> Documents(string scope = null)
        {
            var collection = Collection;
            if (scope != null && String.Equals(TypeName(scope), ConnectionProviderType, StringComparison.Ordinal))
                collection = ConnectionProviderType;
            else if (IsTracked(scope))
            {
                var type = TypeName(scope);
                // MediaResource and MediaLibrary have an explicit shared physical collection.
                collection = type == TrackedReplicationEntities.MediaResource || type == TrackedReplicationEntities.MediaLibrary
                    ? TrackedReplicationEntities.MediaCollection
                    : _resolver.TryResolve(_settings.DatabaseName, type, out var resolved) ? resolved : Collection;
            }
            return _factory.GetDatabase(_settings.BuildConnectionString(), _settings.DatabaseName).GetCollection<BsonDocument>(collection);
        }

        private bool SourceTracked(string scope, EntityHeader org) => IsTracked(scope) && _tracking?.IsSource(org.Id) == true;
        public Task<IReadOnlyList<BsonDocument>> TrackedInventoryAsync(string scope, EntityHeader org,
            string[] ids = null, DateTimeOffset? since = null, DateTimeOffset? until = null, CancellationToken ct = default)
        {
            if (!SourceTracked(scope, org)) throw new InvalidOperationException("Tracked scope requires the configured source organization.");
            return _tracking.ReadAsync(org.Id, TrackedReplicationEntities.EntityBase, TypeName(scope), since, until, ids, ct);
        }

        public async Task<IReadOnlyList<BsonDocument>> ReadTrackedRowsAsync(string scope, EntityHeader org,
            IReadOnlyList<BsonDocument> candidates, CancellationToken ct)
        {
            if (candidates.Count == 0) return Array.Empty<BsonDocument>();
            var stamps = candidates.ToDictionary(x => x["RecordId"].AsString, x => x["LastUpdatedDate"]);
            var rows = await Documents(scope).Find(DateDrivenReplication.And(ScopeFilter(TypeName(scope), org.Id),
                DateDrivenReplication.Ids(stamps.Keys.ToArray()))).ToListAsync(ct);
            return rows.Select(row => TrackedEnvelope(row, org.Id, stamps[row["_id"].AsString])).ToArray();
        }

        public static BsonDocument TrackedEnvelope(BsonDocument row, string org, BsonValue trackingDate)
        {
            var envelope = Envelope(row, org);
            envelope["LastUpdatedDate"] = trackingDate;
            return envelope;
        }

        public async Task<int> CountIdsAsync(string scope, EntityHeader org, string[] ids, CancellationToken ct)
        {
            if (ids == null || ids.Length == 0) return 0;
            if (SourceTracked(scope, org))
                return (await TrackedInventoryAsync(scope, org, ids, ct: ct)).Count;
            return (int)await Documents(scope).CountDocumentsAsync(DateDrivenReplication.And(
                ScopeFilter(TypeName(scope), org.Id), DateDrivenReplication.Ids(ids)), cancellationToken: ct);
        }

        public static BsonDocument ScopeFilter(string type, string owner) =>
            new BsonDocument("OwnerOrganization.Id", owner).Add("EntityType", type)
                .Add("_id", new BsonDocument("$type", "string"));

        public async Task<string[]> DiscoverAsync(EntityHeader organization, CancellationToken ct)
        {
            using var types = await Documents().DistinctAsync<string>("EntityType",
                new BsonDocument("OwnerOrganization.Id", organization.Id).Add("_id", new BsonDocument("$type", "string")), cancellationToken: ct);
            var direct = (await types.ToListAsync(ct)).Where(t => !String.IsNullOrWhiteSpace(t)).Select(t => Prefix + t);
            if (await Documents(Prefix + ConnectionProviderType).CountDocumentsAsync(
                ScopeFilter(ConnectionProviderType, organization.Id), cancellationToken: ct) > 0)
                direct = direct.Concat(new[] { Prefix + ConnectionProviderType });
            var tracked = _tracking == null ? Array.Empty<string>() :
                await _tracking.DiscoverAsync(organization.Id, TrackedReplicationEntities.EntityBase, ct);
            return direct.Concat(tracked.Select(t => TrackedPrefix + t)).Where(Handles)
                .Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToArray();
        }

        // AgentContext's four retired credential fields must never cross environments,
        // including legacy raw BSON that predates the current model.
        private static void RemoveRetiredAgentContextCredentials(BsonDocument document)
        {
            if (document.GetValue("EntityType", BsonNull.Value) != "AgentContext") return;
            foreach (var name in document.Names.Where(name =>
                String.Equals(name, "AzureApiToken", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(name, "AzureApiTokenSecretId", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(name, "VectorDatabaseApiKey", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(name, "VectorDatabaseApiKeySecretId", StringComparison.OrdinalIgnoreCase)).ToArray())
                document.Remove(name);
        }

        public static BsonDocument Envelope(BsonDocument row, string organizationId)
        {
            var payload = (BsonDocument)row.DeepClone();
            RemoveRetiredAgentContextCredentials(payload);
            // The CP credential reference and flag are local even on export/preview.
            if (row["EntityType"] == ConnectionProviderType)
            {
                payload["SecretId"] = BsonNull.Value;
                payload["IsConfigured"] = false;
            }
            return new BsonDocument("_id", row["_id"]).Add("Organization", new BsonDocument("Id", organizationId))
                .Add("EntityType", row["EntityType"]).Add("Payload", payload)
                .Add("LastUpdatedDate", row.GetValue("LastUpdatedDate", BsonNull.Value));
        }

        // Compare active managed definitions, not retained tombstones. The ordinary
        // replication and tracked/additive membership scopes remain unchanged.
        public BsonDocument InventoryScopeFilter(string scope, string owner, string[] ids)
        {
            var filter=ScopeFilter(TypeName(scope),owner);
            if (!IsTracked(scope))
                filter.Add("IsDeleted",new BsonDocument("$ne",true));
            return ReplicationReconciliation.Restrict(filter,ids);
        }

        public async Task<ReplicationIdentity[]> InventoryAsync(string scope, EntityHeader organization,
            string[] ids, bool source, CancellationToken ct)
        {
            if (ids!=null && ids.Length==0) return Array.Empty<ReplicationIdentity>();
            IReadOnlyList<BsonDocument> tracked=null;
            if (source && IsTracked(scope))
            {
                tracked=await TrackedInventoryAsync(scope,organization,ids,ct:ct);
                ids=tracked.Select(x=>x["RecordId"].AsString).ToArray();
                if (ids.Length==0) return Array.Empty<ReplicationIdentity>();
            }
            var type=TypeName(scope);
            var rows=await Documents(scope).Find(InventoryScopeFilter(scope,organization.Id,ids))
                .Project<BsonDocument>(ReplicationReconciliation.Projection()).ToListAsync(ct);
            if (tracked!=null && rows.Count!=tracked.Count)
                throw new InvalidOperationException("A tracked source record is missing; inventory is incomplete.");
            var result=rows.Select(row=>ReplicationReconciliation.Identity(row,type)).ToArray();
            if (!source && !IsTracked(scope) && _types.Value.TryGetValue(type,out var entityType))
            {
                var metadata=entityType.GetTypeInfo().GetCustomAttribute<global::LagoVista.Core.Attributes.EntityDescriptionAttribute>();
                foreach (var row in result)
                {
                    row.ReviewUrl=ReplicationReconciliation.NativeUrl(metadata?.EditUIUrl,row.Id,false);
                    if (ReplicationReconciliation.ReviewedDeleteType(type))
                        row.DeleteUrl=ReplicationReconciliation.NativeUrl(metadata?.DeleteUrl,row.Id,true);
                }
            }
            return result;
        }

        public async Task<IReadOnlyList<BsonDocument>> ReadAsync(string scope, EntityHeader organization, bool source, CancellationToken ct)
        {
            if (source && IsTracked(scope))
                return await ReadTrackedRowsAsync(scope, organization, await TrackedInventoryAsync(scope, organization, ct: ct), ct);
            var rows = await Documents(scope).Find(ScopeFilter(TypeName(scope), organization.Id)).ToListAsync(ct);
            return rows.Select(row => Envelope(row, organization.Id)).ToArray();
        }

        public async Task<IReadOnlyList<BsonDocument>> ReadChangesAsync(string scope, EntityHeader organization,
            DateTimeOffset since, DateTimeOffset until, CancellationToken ct)
        {
            if (IsTracked(scope))
                return await ReadTrackedRowsAsync(scope, organization, await TrackedInventoryAsync(scope, organization, since: since, until: until, ct: ct), ct);
            var rows = await Documents(scope).Find(DateDrivenReplication.And(ScopeFilter(TypeName(scope),organization.Id),
                DateDrivenReplication.Window(since,until))).ToListAsync(ct);
            return rows.Select(row=>Envelope(row,organization.Id)).ToArray();
        }

        public async Task<IReadOnlyList<BsonDocument>> ReadIdsAsync(string scope, EntityHeader organization, string[] ids, CancellationToken ct)
        {
            if (ids == null || ids.Length == 0) return Array.Empty<BsonDocument>();
            if (SourceTracked(scope, organization))
                return await ReadTrackedRowsAsync(scope, organization, await TrackedInventoryAsync(scope, organization, ids, ct: ct), ct);
            var rows = await Documents(scope).Find(DateDrivenReplication.And(ScopeFilter(TypeName(scope),organization.Id),
                DateDrivenReplication.Ids(ids))).ToListAsync(ct);
            return rows.Select(row=>Envelope(row,organization.Id)).ToArray();
        }

        public async Task<int> CountAsync(string scope, EntityHeader organization, CancellationToken ct) =>
            SourceTracked(scope, organization) ? (await TrackedInventoryAsync(scope, organization, ct: ct)).Count :
            (int)await Documents(scope).CountDocumentsAsync(ScopeFilter(TypeName(scope),organization.Id),cancellationToken:ct);

        public Task ValidateAsync(string scope, EntityHeader organization, IReadOnlyList<BsonDocument> source,
            IReadOnlyList<BsonDocument> destination, CancellationToken ct)
        {
            var type = TypeName(scope);
            foreach (var row in source.Concat(destination))
            {
                if (row.GetValue("EntityType", BsonNull.Value) != type ||
                    !row.GetValue("Payload", BsonNull.Value).IsBsonDocument ||
                    row["Payload"]["_id"] != row["_id"] || row["Payload"]["EntityType"] != type ||
                    row["Payload"]["OwnerOrganization"]["Id"] != row["Organization"]["Id"])
                    throw new InvalidOperationException("Invalid EntityBase replication payload.");
            }
            return Task.CompletedTask;
        }

        public bool IsRepairOnly(BsonDocument source, BsonDocument destination) => false;

        public static BsonDocument BuildDocument(BsonDocument source, BsonDocument current, EntityHeader organization,
            EntityHeader user, string databaseName, string now)
        {
            var copy = DateDrivenReplication.Copy(source["Payload"].AsBsonDocument,DateDrivenReplication.Header(organization),DateDrivenReplication.Header(user));
            RemoveRetiredAgentContextCredentials(copy);
            if (copy["EntityType"] == ConnectionProviderType)
            {
                copy["SecretId"] = current?.GetValue("SecretId", BsonNull.Value) ?? BsonNull.Value;
                copy["IsConfigured"] = current?.GetValue("IsConfigured", BsonBoolean.False) ?? BsonBoolean.False;
            }
            return copy;
        }

        private async Task InvalidateAsync(string type, string org, string id, BsonDocument old, BsonDocument updated)
        {
            if (_cache != null)
            {
                await _cache.RemoveAsync((_settings.DatabaseName + "-" + type + "-" + id).ToLowerInvariant());
                // AgentToolBox predates the generic document cache and uses a separate key lookup.
                // This compatibility invalidation does not affect discovery or manifest eligibility.
                if (type == "AgentToolBox")
                    foreach (var key in new[] { old?.GetValue("Key", BsonNull.Value), updated.GetValue("Key", BsonNull.Value) }
                        .Where(v => v != null && v.IsString).Select(v => v.AsString).Distinct())
                        await _cache.RemoveAsync(("platform-toolbox:v2:" + key + "-" + org).ToLowerInvariant());
            }
            if (_lists != null && _types.Value.TryGetValue(type, out var entityType))
                await _lists.InvalidateAsync(org, entityType);
        }

        public async Task<ApplicationDataReplicationResult> ApplyAsync(string scope, EntityHeader organization, EntityHeader user,
            IReadOnlyList<BsonDocument> source, IReadOnlyList<BsonDocument> destination,
            ApplicationDataReplicationResult comparison, CancellationToken ct)
        {
            var type = TypeName(scope);
            await ValidateAsync(scope, organization, source, destination, ct);
            var result = new ApplicationDataReplicationResult();
            result.Unchanged.AddRange(comparison.Unchanged);
            result.DestinationOnly.AddRange(comparison.DestinationOnly);
            var byId = source.ToDictionary(x => x["_id"].AsString);
            var existing = destination.ToDictionary(x => x["_id"].AsString);
            var collection = Documents(scope);
            foreach (var id in comparison.Created.Concat(comparison.Updated))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var filter = ScopeFilter(type, organization.Id);
                    filter["_id"] = id;
                    existing.TryGetValue(id,out var previous);
                    var current = previous == null ? null : previous["Payload"].AsBsonDocument;
                    var replacement = BuildDocument(byId[id],current,organization,user,_settings.DatabaseName,null);
                    bool created;
                    if (type == ConnectionProviderType)
                    {
                        // Atomic field update: never overwrite local credentials, including a concurrent rotation.
                        var fields = (BsonDocument)replacement.DeepClone();
                        fields.Remove("_id");
                        fields.Remove("SecretId");
                        fields.Remove("IsConfigured");
                        var update = new BsonDocument("$set", fields).Add("$setOnInsert",
                            new BsonDocument("SecretId", BsonNull.Value).Add("IsConfigured", false));
                        var written = await collection.UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = true }, ct);
                        created = written.UpsertedId != null;
                    }
                    else
                    {
                        var written = await collection.ReplaceOneAsync(filter,replacement,new ReplaceOptions { IsUpsert=true },ct);
                        created = written.UpsertedId != null;
                    }
                    await InvalidateAsync(type,organization.Id,id,current,replacement);
                    (created ? result.Created : result.Updated).Add(id);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { result.Failed[id] = ex is MongoWriteException ? "EntityBase write rejected; verify ID and destination scope." : ex.GetType().Name; }
            }
            return result;
        }
    }
}
