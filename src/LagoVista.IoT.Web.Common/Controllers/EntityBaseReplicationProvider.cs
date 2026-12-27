using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.CloudStorage.Storage.StorageProviders;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.Core.Attributes;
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
    public sealed class EntityBaseReplicationProvider : ICollectionReplicationProvider
    {
        public const string Prefix = "entity-base:";
        private const string Collection = DocumentCollectionNameResolver.EntitiesCollectionName;
        private readonly IMongoDocumentStorageConnectionSettings _settings;
        private readonly IMongoStorageClientFactory _factory;
        private readonly IDocumentCollectionNameResolver _resolver;
        private readonly ICacheProvider _cache;
        private readonly IEntityListCacheInvalidator _lists;
        private readonly Lazy<Dictionary<string, Type>> _types;

        public EntityBaseReplicationProvider(IMongoDocumentStorageConnectionSettings settings,
            IMongoStorageClientFactory factory, IDocumentCollectionNameResolver resolver,
            ICacheProvider cache = null, IEntityListCacheInvalidator lists = null)
        {
            _settings = settings;
            _factory = factory;
            _resolver = resolver;
            _cache = cache;
            _lists = lists;
            _types = new Lazy<Dictionary<string, Type>>(() => AppDomain.CurrentDomain.GetAssemblies()
                .SelectMany(Types).Where(t => EligibleType(t) &&
                    _resolver.Resolve(_settings.DatabaseName, t) == Collection)
                .GroupBy(t => t.Name, StringComparer.Ordinal).Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal));
        }

        private static IEnumerable<Type> Types(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null); }
        }

        private static bool Sensitive(string name) => System.Text.RegularExpressions.Regex.IsMatch(name,
            "Credential|Secret|Password|PrivateKey|ApiKey|AccessToken|RefreshToken|SessionToken|SigningKey|ConnectionString|ApiToken",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        public static bool EligibleType(Type type) => typeof(EntityBase).IsAssignableFrom(type) &&
            !type.IsAbstract && type.IsDefined(typeof(PlatformDefinitionAttribute), true) &&
            CollectionReplicationController.Eligible(type.Name) && !type.GetProperties().Any(p => Sensitive(p.Name));

        public bool Handles(string scope) => scope != null && scope.StartsWith(Prefix, StringComparison.Ordinal) &&
            _types.Value.ContainsKey(scope.Substring(Prefix.Length));

        private string TypeName(string scope) => Handles(scope) ? scope.Substring(Prefix.Length) :
            throw new InvalidOperationException("EntityBase scope is not an eligible platform definition.");

        private IMongoCollection<BsonDocument> Documents() =>
            _factory.GetDatabase(_settings.BuildConnectionString(), _settings.DatabaseName).GetCollection<BsonDocument>(Collection);

        public static BsonDocument ScopeFilter(string type, string owner) =>
            new BsonDocument("OwnerOrganization.Id", owner).Add("EntityType", type)
                .Add("_id", new BsonDocument("$type", "string"));

        public async Task<string[]> DiscoverAsync(EntityHeader organization, CancellationToken ct)
        {
            using var types = await Documents().DistinctAsync<string>("EntityType",
                new BsonDocument("OwnerOrganization.Id", organization.Id).Add("IsDeleted", new BsonDocument("$ne", true)), cancellationToken: ct);
            return (await types.ToListAsync(ct)).Where(t => t != null && _types.Value.ContainsKey(t))
                .Select(t => Prefix + t).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToArray();
        }

        private static bool ContainsSensitive(BsonValue value) => value.IsBsonDocument
            ? value.AsBsonDocument.Elements.Any(item=>Sensitive(item.Name) || ContainsSensitive(item.Value))
            : value.IsBsonArray && value.AsBsonArray.Any(ContainsSensitive);

        public static BsonDocument Envelope(BsonDocument row, string organizationId)
        {
            if (ContainsSensitive(row)) throw new InvalidOperationException("Credential-bearing EntityBase record requires a dedicated policy.");
            return new BsonDocument("_id", row["_id"]).Add("Organization", new BsonDocument("Id", organizationId))
                .Add("EntityType", row["EntityType"]).Add("Payload", row.DeepClone())
                .Add("LastUpdatedDate", row.GetValue("LastUpdatedDate", BsonNull.Value));
        }

        public async Task<IReadOnlyList<BsonDocument>> ReadAsync(string scope, EntityHeader organization, bool source, CancellationToken ct)
        {
            var rows = await Documents().Find(ScopeFilter(TypeName(scope), organization.Id)).ToListAsync(ct);
            return rows.Select(row => Envelope(row, organization.Id)).ToArray();
        }

        public async Task<IReadOnlyList<BsonDocument>> ReadChangesAsync(string scope, EntityHeader organization,
            DateTimeOffset since, DateTimeOffset until, CancellationToken ct)
        {
            var rows = await Documents().Find(DateDrivenReplication.And(ScopeFilter(TypeName(scope),organization.Id),
                DateDrivenReplication.Window(since,until))).ToListAsync(ct);
            return rows.Select(row=>Envelope(row,organization.Id)).ToArray();
        }

        public async Task<IReadOnlyList<BsonDocument>> ReadIdsAsync(string scope, EntityHeader organization, string[] ids, CancellationToken ct)
        {
            var rows = await Documents().Find(DateDrivenReplication.And(ScopeFilter(TypeName(scope),organization.Id),
                DateDrivenReplication.Ids(ids))).ToListAsync(ct);
            return rows.Select(row=>Envelope(row,organization.Id)).ToArray();
        }

        public async Task<int> CountAsync(string scope, EntityHeader organization, CancellationToken ct) =>
            (int)await Documents().CountDocumentsAsync(ScopeFilter(TypeName(scope),organization.Id),cancellationToken:ct);

        public Task ValidateAsync(string scope, EntityHeader organization, IReadOnlyList<BsonDocument> source,
            IReadOnlyList<BsonDocument> destination, CancellationToken ct)
        {
            var type = TypeName(scope);
            foreach (var row in source.Concat(destination))
            {
                if (row.GetValue("EntityType", BsonNull.Value) != type ||
                    !row.GetValue("Payload", BsonNull.Value).IsBsonDocument ||
                    ContainsSensitive(row["Payload"]) || row["Payload"]["_id"] != row["_id"] || row["Payload"]["EntityType"] != type ||
                    row["Payload"]["OwnerOrganization"]["Id"] != row["Organization"]["Id"])
                    throw new InvalidOperationException("Invalid EntityBase replication payload.");
            }
            return Task.CompletedTask;
        }

        public bool IsRepairOnly(BsonDocument source, BsonDocument destination) => false;

        public static BsonDocument BuildDocument(BsonDocument source, BsonDocument current, EntityHeader organization,
            EntityHeader user, string databaseName, string now)
        {
            if (ContainsSensitive(source["Payload"])) throw new InvalidOperationException("Credential-bearing EntityBase record.");
            return DateDrivenReplication.Copy(source["Payload"].AsBsonDocument,DateDrivenReplication.Header(organization),DateDrivenReplication.Header(user));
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
            if (_lists != null) await _lists.InvalidateAsync(org, _types.Value[type]);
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
            var collection = Documents();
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
                    var written = await collection.ReplaceOneAsync(filter,replacement,new ReplaceOptions { IsUpsert=true },ct);
                    await InvalidateAsync(type,organization.Id,id,current,replacement);
                    (written.UpsertedId != null ? result.Created : result.Updated).Add(id);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { result.Failed[id] = ex is MongoWriteException ? "EntityBase write rejected; verify ID and destination scope." : ex.Message; }
            }
            return result;
        }
    }
}
