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
    // Local publication, ownership, operational metadata and credentials never travel in the payload.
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
                .Add("IsDeleted", new BsonDocument("$ne", true)).Add("_id", new BsonDocument("$type", "string"));

        public async Task<string[]> DiscoverAsync(EntityHeader organization, CancellationToken ct)
        {
            using var types = await Documents().DistinctAsync<string>("EntityType",
                new BsonDocument("OwnerOrganization.Id", organization.Id).Add("IsDeleted", new BsonDocument("$ne", true)), cancellationToken: ct);
            return (await types.ToListAsync(ct)).Where(t => t != null && _types.Value.ContainsKey(t))
                .Select(t => Prefix + t).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToArray();
        }

        private static readonly HashSet<string> Local = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "_id", "id", "StoredId", "EntityType", "Organization", "OwnerOrganization", "OwnerUser", "BusinessUnit",
            "IsPublic", "PublicPromotedBy", "PublicPromotionDate", "DatabaseName", "ETag", "_etag",
            "CreationDate", "CreatedBy", "LastUpdatedDate", "LastUpdatedBy", "Revision", "RevisionTimeStamp",
            "AuditHistory", "AiEntitySessions", "ReadinessStatus", "ReadinessReport", "ReadinessChecks", "ChecklistStatus",
            "MasterStatus", "IsDeleted", "DeletedBy", "DeletionDate", "DeprecatedBy", "DeprecationDate",
            "ClonedFromId", "ClonedFromOrg", "ClonedRevision", "LastVectorIndexSha256Hex", "LastVectorIndexVersion",
            "Sha256Hex", "Stars", "RatingsCount", "Ratings", "Discussions", "ShouldVectorIndex", "_t"
        };

        private static bool ContainsSensitive(BsonValue value)
        {
            if (value.IsBsonDocument)
                return value.AsBsonDocument.Elements.Any(e => Sensitive(e.Name) || ContainsSensitive(e.Value));
            return value.IsBsonArray && value.AsBsonArray.Any(ContainsSensitive);
        }

        private static BsonDocument Payload(BsonDocument row)
        {
            var result = new BsonDocument();
            foreach (var item in row.Elements.Where(e => !Local.Contains(e.Name)).OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                if (Sensitive(item.Name) || ContainsSensitive(item.Value))
                    throw new InvalidOperationException("EntityBase contains credential-bearing fields and requires a dedicated replication policy.");
                // The Mongo LagoVistaIcon serializer reads legacy {Value: "..."} wrappers
                // and writes strings. Compare that same logical value across environments.
                var value = item.Value;
                if (item.Name == "Icon" && value.IsBsonDocument && value.AsBsonDocument.ElementCount == 1)
                {
                    var icon = value.AsBsonDocument.GetValue("Value", value.AsBsonDocument.GetValue("value", BsonNull.Value));
                    if (icon.IsString && !String.IsNullOrWhiteSpace(icon.AsString))
                        value = icon;
                }
                result.Add(item.Name, value.DeepClone());
            }
            return result;
        }

        public static BsonDocument Envelope(BsonDocument row, string organizationId) =>
            new BsonDocument("_id", row["_id"]).Add("Organization", new BsonDocument("Id", organizationId))
                .Add("EntityType", row["EntityType"]).Add("Payload", Payload(row))
                .Add("LastUpdatedDate", row.GetValue("LastUpdatedDate", BsonNull.Value));

        public async Task<IReadOnlyList<BsonDocument>> ReadAsync(string scope, EntityHeader organization, bool source, CancellationToken ct)
        {
            var rows = await Documents().Find(ScopeFilter(TypeName(scope), organization.Id)).ToListAsync(ct);
            return rows.Select(row => Envelope(row, organization.Id)).ToArray();
        }

        public Task ValidateAsync(string scope, EntityHeader organization, IReadOnlyList<BsonDocument> source,
            IReadOnlyList<BsonDocument> destination, CancellationToken ct)
        {
            var type = TypeName(scope);
            foreach (var row in source.Concat(destination))
            {
                if (row.GetValue("EntityType", BsonNull.Value) != type ||
                    !row.GetValue("Payload", BsonNull.Value).IsBsonDocument ||
                    row["Payload"].AsBsonDocument.Elements.Any(e => Local.Contains(e.Name) || Sensitive(e.Name) || ContainsSensitive(e.Value)))
                    throw new InvalidOperationException("Invalid EntityBase replication payload.");
            }
            return Task.CompletedTask;
        }

        public bool IsRepairOnly(BsonDocument source, BsonDocument destination) => false;

        private static BsonDocument Header(EntityHeader value) =>
            new BsonDocument("Id", value.Id).Add("Text", value.Text ?? "");

        // Use the fresh destination document as the base; public promotion and all local
        // operational fields remain intact. New records are private until promoted in LIVE.
        public static BsonDocument BuildDocument(BsonDocument source, BsonDocument current, EntityHeader organization,
            EntityHeader user, string databaseName, string now)
        {
            var payload = source["Payload"].AsBsonDocument;
            if (payload.Elements.Any(e => Local.Contains(e.Name) || Sensitive(e.Name) || ContainsSensitive(e.Value)))
                throw new InvalidOperationException("Invalid EntityBase business payload.");
            var id = source["_id"].AsString;
            var document = current == null
                ? new BsonDocument("_id", id).Add("StoredId", id).Add("EntityType", source["EntityType"])
                    .Add("OwnerOrganization", Header(organization)).Add("IsPublic", false)
                    .Add("IsDeleted", false).Add("DatabaseName", databaseName)
                    .Add("CreationDate", now).Add("CreatedBy", Header(user)).Add("Revision", 1)
                : (BsonDocument)current.DeepClone();
            foreach (var key in document.Names.Where(name => !Local.Contains(name) && !Sensitive(name)).ToArray())
                document.Remove(key);
            foreach (var item in payload.Elements)
                document[item.Name] = item.Value.DeepClone();
            document["LastUpdatedDate"] = now;
            document["LastUpdatedBy"] = Header(user);
            document["ETag"] = Guid.NewGuid().ToString("N");
            if (current != null)
                document["Revision"] = current.GetValue("Revision", 0).ToInt32() + 1;
            document["RevisionTimeStamp"] = now;
            // Rebuildable hashes/index stamps must not claim to represent changed content.
            document["Sha256Hex"] = BsonNull.Value;
            document["LastVectorIndexSha256Hex"] = BsonNull.Value;
            return document;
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
                    var create = comparison.Created.Contains(id);
                    var filter = ScopeFilter(type, organization.Id);
                    filter["_id"] = id;
                    var current = await collection.Find(filter).FirstOrDefaultAsync(ct);
                    if (create ? current != null : current == null || !Envelope(current, organization.Id).Equals(existing[id]))
                        throw new InvalidOperationException("Destination changed after preview. Check again.");
                    var replacement = BuildDocument(byId[id], current, organization, user, _settings.DatabaseName,
                        DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                    if (create)
                        await collection.InsertOneAsync(replacement, cancellationToken: ct);
                    else
                    {
                        filter.Add("ETag", current.GetValue("ETag", BsonNull.Value));
                        var written = await collection.ReplaceOneAsync(filter, replacement, cancellationToken: ct);
                        if (written.MatchedCount != 1) throw new InvalidOperationException("Destination changed during synchronization. Check again.");
                    }
                    await InvalidateAsync(type, organization.Id, id, current, replacement);
                    (create ? result.Created : result.Updated).Add(id);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { result.Failed[id] = ex is MongoWriteException ? "EntityBase write rejected; verify ID and destination scope." : ex.Message; }
            }
            return result;
        }
    }
}
