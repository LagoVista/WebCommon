using Microsoft.Extensions.Configuration;
using LagoVista.Core.Interfaces;
using LagoVista.Core.Security;
using System.Net.Http;
using JsonConvert = Newtonsoft.Json.JsonConvert;
using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Storage.StorageProviders.File;
using MongoDB.Bson.Serialization;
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
    // A registered storage provider uses the same manifest, signed snapshot, preview and journal.
    // Scope names include the provider and its data-selected identities; they never name a raw table.
    public interface ICollectionReplicationProvider
    {
        bool Handles(string scope);
        Task<string[]> DiscoverAsync(EntityHeader organization, CancellationToken ct);
        Task<IReadOnlyList<BsonDocument>> ReadAsync(string scope, EntityHeader organization, bool source, CancellationToken ct);
        Task<IReadOnlyList<BsonDocument>> ReadChangesAsync(string scope, EntityHeader organization, DateTimeOffset since, DateTimeOffset until, CancellationToken ct);
        Task<IReadOnlyList<BsonDocument>> ReadIdsAsync(string scope, EntityHeader organization, string[] ids, CancellationToken ct);
        Task<int> CountAsync(string scope, EntityHeader organization, CancellationToken ct);
        Task ValidateAsync(string scope, EntityHeader organization, IReadOnlyList<BsonDocument> source,
            IReadOnlyList<BsonDocument> destination, CancellationToken ct);
        bool IsRepairOnly(BsonDocument source, BsonDocument destination);
        Task<ApplicationDataReplicationResult> ApplyAsync(string scope, EntityHeader organization, EntityHeader user,
            IReadOnlyList<BsonDocument> source, IReadOnlyList<BsonDocument> destination,
            ApplicationDataReplicationResult comparison, CancellationToken ct);
    }

    public sealed class CollectionReplicationManifest : IApplicationDataETagRecord
    {
        public NormalizedId32 Id { get; set; }
        public EntityHeader Organization { get; set; }
        public UtcTimestamp CreationDate { get; set; }
        public UtcTimestamp LastUpdatedDate { get; set; }
        public string ETag { get; set; }
        public string CollectionName { get; set; }
        public string DisplayName { get; set; }
        public bool Enabled { get; set; }
        public string[] RecordIds { get; set; } = Array.Empty<string>();
        public bool AutoSyncEnabled { get; set; } = true;
        public int SyncOrder { get; set; }
        public string[] ExcludedFields { get; set; } = Array.Empty<string>();
        public DateTime? LastSyncDate { get; set; }
        public DateTime? LastSyncAttemptDate { get; set; }
        public DateTime? LastFullReconciliationDate { get; set; }
        public DateTime? LastCheckedDate { get; set; }
        public DateTime? LastAppliedDate { get; set; }
        public int? DevRecordCount { get; set; }
        public int? LiveRecordCount { get; set; }

        public ApplicationDataReplicationManifest Scope() => new ApplicationDataReplicationManifest
        {
            CollectionName = CollectionName, Enabled = Enabled, RecordIds = RecordIds
        };
    }

    public sealed class ReplicationSettingsInput
    {
        public string CollectionName { get; set; }
        // Null preserves the existing name for older clients; an empty string clears it.
        public bool? AutoSyncEnabled { get; set; }
        public int? SyncOrder { get; set; }
        public string DisplayName { get; set; }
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

    public sealed class TrackedReplicationBootstrapInput
    {
        public string CollectionName { get; set; }
        public string[] RecordIds { get; set; } = Array.Empty<string>();
        public bool Repair { get; set; }
    }

    public sealed class SyncConfirmation
    {
        public string PreviewToken { get; set; }
        public string ExpectedVersion { get; set; }
    }

    public sealed class ReplicationPreview
    {
        public string PreviewToken { get; set; }
        public string ManifestVersion { get; set; }
        public DateTimeOffset? SourceTimestamp { get; set; }
        public int? DevRecordCount { get; set; }
        public int? LiveRecordCount { get; set; }
        public string Destination { get; set; } = "Supplied DEV snapshot";
        public ApplicationDataReplicationResult Comparison { get; set; }
        public string[] PotentialConflicts { get; set; }
        public string[] MissingTrackedIds { get; set; }
        public MediaTransferSummary MediaTransfer { get; set; }
    }

    public sealed class RegistrySyncRun
    {
        public DateTime StartedUtc { get; set; }
        public DateTime? SourceTimestamp { get; set; }
        public string Action { get; set; }
        public int? DevRecordCount { get; set; }
        public int? LiveRecordCount { get; set; }
        public string[] PotentialConflicts { get; set; }
        public int Unchanged { get; set; }
        public string[] Created { get; set; }
        public string[] Updated { get; set; }
        public string[] DestinationOnly { get; set; }
        public Dictionary<string,string> Failed { get; set; }
        public MediaTransferSummary MediaTransfer { get; set; }

        public static RegistrySyncRun FromJournal(BsonDocument row)
        {
            string[] Ids(string key) => row.GetValue(key,new BsonArray()).AsBsonArray.Select(x=>x.AsString).ToArray();
            int? Count(string key) => row.GetValue(key,BsonNull.Value).IsInt32 ? row[key].AsInt32 : (int?)null;
            return new RegistrySyncRun {
                StartedUtc = row["StartedUtc"].AsBsonDateTime.ToUniversalTime(),
                SourceTimestamp = row.GetValue("SourceTimestamp", BsonNull.Value).IsBsonDateTime ? row["SourceTimestamp"].ToUniversalTime() : (DateTime?)null,
                Action = row.GetValue("Action","Sync").AsString,
                DevRecordCount = Count("DevRecordCount"), LiveRecordCount = Count("LiveRecordCount"),
                PotentialConflicts = Ids("PotentialConflicts"),
                Created = Ids("Created"), Updated = Ids("Updated"), DestinationOnly = Ids("DestinationOnly"),
                Unchanged = row["Unchanged"].AsInt32,
                Failed = row["Failed"].AsBsonArray.ToDictionary(x=>x["Id"].AsString,x=>x["Reason"].AsString),
                MediaTransfer = row.GetValue("MediaTransfer", BsonNull.Value).IsBsonDocument
                    ? BsonSerializer.Deserialize<MediaTransferSummary>(row["MediaTransfer"].AsBsonDocument) : null
            };
        }
    }

    public sealed class RegistrySyncHistory
    {
        public RegistrySyncRun[] Runs { get; set; }
        public Dictionary<string,string> Names { get; set; } = new Dictionary<string,string>();
    }

    [Authorize, SystemAdmin, ApiController]
    [Route("api/sysadmin/collection-replication")]
    public partial class CollectionReplicationController : LagoVistaBaseController
    {
        private readonly IConfiguration _config;
        private string Owner => _config["DefinitionRelease:DevOrganizationId"];
        private string Target => Dev ? Owner : _config["DefinitionRelease:LiveOrganizationId"];
        private bool Coordinator => !Dev && String.Equals(_config["DefinitionRelease:Mode"], "Coordinator", StringComparison.OrdinalIgnoreCase)
            && (String.Equals(_environment.EnvironmentName,"LIVE",StringComparison.OrdinalIgnoreCase) ||
                String.Equals(_environment.EnvironmentName,"Production",StringComparison.OrdinalIgnoreCase));
        private static bool Valid(string id) => Guid.TryParseExact(id,"N",out var value) && value != Guid.Empty;
        private bool Local => (Dev || Coordinator) && Valid(Target);
        private const string Registry = "RegistryModelRecord";
        internal const string Discovery = "_inventory";
        internal const string ProviderPrefix = "product-catalog:";
        internal static bool ProviderScope(string name) => name?.StartsWith(ProviderPrefix, StringComparison.OrdinalIgnoreCase) == true ||
            name?.StartsWith(EntityBaseReplicationProvider.Prefix, StringComparison.OrdinalIgnoreCase) == true ||
            name?.StartsWith(EntityBaseReplicationProvider.TrackedPrefix, StringComparison.OrdinalIgnoreCase) == true ||
            name?.StartsWith("sample-application-data:", StringComparison.OrdinalIgnoreCase) == true;
        private ICollectionReplicationProvider Provider(string scope) => _providers.SingleOrDefault(p=>p.Handles(scope));
        [NonAction]
        public static async Task<int> CountProviderScopeAsync(ICollectionReplicationProvider provider, string scope, EntityHeader organization, string[] ids, CancellationToken ct) =>
            ids?.Length > 0 ? (provider is EntityBaseReplicationProvider entities && EntityBaseReplicationProvider.IsTracked(scope)
                ? await entities.CountIdsAsync(scope, organization, ids, ct)
                : (await provider.ReadIdsAsync(scope, organization, ids, ct)).Count) :
                await provider.CountAsync(scope, organization, ct);
        private bool Supported(string scope) => Eligible(scope) && (!ProviderScope(scope) || Provider(scope) != null);
        private EntityHeader Organization(string id) => EntityHeader.Create(id,
            _config[id == Owner ? "DefinitionRelease:DevOrganizationName" : "DefinitionRelease:LiveOrganizationName"] ?? "Software Logistics");
        internal static async Task<string[]> DiscoverWithProvidersAsync(IMongoDatabase db, EntityHeader org,
            IEnumerable<ICollectionReplicationProvider> providers, CancellationToken ct)
        {
            var names = (await DiscoverAsync(db, org.Id, ct)).Where(n=>!ProviderScope(n)).ToList();
            foreach (var provider in providers)
                names.AddRange(await provider.DiscoverAsync(org, ct));
            return names.Distinct(StringComparer.Ordinal).OrderBy(x=>x,StringComparer.Ordinal).ToArray();
        }

        // Manifests select business collections. Only the replication protocol's own
        // state, Mongo system namespaces and invalid route/collection names are reserved.
        private static readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Discovery, nameof(CollectionReplicationManifest), "ApplicationDataReplicationManifest", "CollectionReplicationRun", TrackedReplicationEntities.Collection
        };

        internal static bool Eligible(string name) =>
            !String.IsNullOrWhiteSpace(name) && !Reserved.Contains(name) &&
            !name.StartsWith("system.",StringComparison.OrdinalIgnoreCase) &&
            name != "." && name != ".." &&
            !name.Any(ch=>Char.IsControl(ch) || ch == '/' || ch == '\\' || ch == '$');

        private static string ManifestId(string name)
        {
            if (name == Registry) return "B04E555AFCC84DD2A759B99E8C91DC64";
            using var sha = System.Security.Cryptography.SHA256.Create();
            var key = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes("ApplicationData:" + name));
            return Convert.ToHexString(key,0,16);
        }

        internal static async Task<string[]> DiscoverAsync(IMongoDatabase db,string owner,CancellationToken ct)
        {
            using var cursor = await db.ListCollectionNamesAsync(cancellationToken:ct);
            var names = new List<string>();
            foreach (var name in (await cursor.ToListAsync(ct)).Where(x=>Eligible(x) && !ProviderScope(x)).OrderBy(x=>x,StringComparer.Ordinal))
            {
                var filter = new BsonDocument("Organization.Id",owner).Add("_id",new BsonDocument("$type","string"));
                var row = await db.GetCollection<BsonDocument>(name).Find(filter)
                    .Project<BsonDocument>(new BsonDocument("_id",1)).Limit(1).FirstOrDefaultAsync(ct);
                if (row != null) names.Add(name);
            }
            return names.ToArray();
        }

        [NonAction]
        public static string SignedExportPathAndQuery(Uri url)
        {
            // The validator signs HttpRequest.Path + QueryString, not the raw escaped URI.
            // ASP.NET decodes allowed path characters (notably the ':' in product scopes)
            // and PathString re-escapes only characters that need escaping.
            return Microsoft.AspNetCore.Http.PathString.FromUriComponent(url.AbsolutePath).ToString() + url.Query;
        }

        private async Task<HttpResponseMessage> FetchAsync(Uri root,string collection,CancellationToken ct, DateTimeOffset? since = null, string[] ids = null)
        {
            var url = new Uri(root, "/api/collection-replication/export/" + Uri.EscapeDataString(collection));
            if (since.HasValue)
                url = new Uri(url.AbsoluteUri + "?since=" + Uri.EscapeDataString(since.Value.ToString("O")) +
                    String.Concat((ids ?? Array.Empty<string>()).Select(id => "&recordIds=" + Uri.EscapeDataString(id))));
            return await FetchSignedAsync(url,ct);
        }

        private async Task<HttpResponseMessage> FetchSignedAsync(Uri url,CancellationToken ct)
        {
            var path = SignedExportPathAndQuery(url);
            var headers = new SignedRequestHeaderBuilder().BuildHeaders(
                new SignedRequestHeaderBuildContext
                {
                    Profile = SignedRequestCanonicalProfile.ServiceHttpV1,
                    RequestId = Guid.NewGuid().ToString("N").ToUpperInvariant(),
                    DateUtc = DateTimeOffset.UtcNow,
                    Version = String.IsNullOrWhiteSpace(signing.Version) ? "1" : signing.Version,
                    AppKey = signing.AppKey,
                    SigningKeyId = signing.ServiceSigningKeyId,
                    PrivateKeyMaterial = signing.ServiceSigningPrivateKeyMaterial,
                    Method = "GET", PathAndQuery = path, Body = Array.Empty<byte>()
                });

            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                foreach (var header in headers)
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);

                return await Client.SendAsync(request,ct);
            }
        }

        private async Task<MediaObjectRead> FetchMediaAsync(Uri root, MediaRevisionObject item, bool bytes, CancellationToken ct, string scope = MediaRevisionReplication.Scope)
        {
            var url=new Uri(root, "/api/collection-replication/media-object/" + Uri.EscapeDataString(item.ResourceId) +
                "?key=" + Uri.EscapeDataString(item.Key) + "&fingerprintOnly=" + (bytes ? "false" : "true") +
                (scope==ProducedArtifactReplicationProvider.Scope ? "&scope=" + Uri.EscapeDataString(scope) : ""));
            using var response=await FetchSignedAsync(url,ct);
            if (!response.IsSuccessStatusCode)
            {
                var code=response.Headers.TryGetValues(MediaRevisionReplication.ErrorHeader,out var reasons)
                    ? reasons.FirstOrDefault() : null;
                throw new InvalidOperationException("Signed source object access failed: HTTP " + (int)response.StatusCode +
                    (MediaRevisionReplication.KnownSourceError(code) ? " (" + code + ")." : "."));
            }
            if (!bytes)
                return new MediaObjectRead { Fingerprint=JsonConvert.DeserializeObject<MediaObjectFingerprint>(await response.Content.ReadAsStringAsync(ct)) };
            var data=await response.Content.ReadAsByteArrayAsync(ct);
            if (!response.Headers.TryGetValues(MediaRevisionReplication.HashHeader,out var hashes))
                throw new InvalidOperationException("Source did not return a content fingerprint.");
            return new MediaObjectRead { Bytes=data, Fingerprint=new MediaObjectFingerprint {
                ResourceId=item.ResourceId, Key=item.Key, Size=data.LongLength, Sha256=hashes.SingleOrDefault(),
                ContentType=response.Content.Headers.ContentType?.MediaType }};
        }

        [McpEndpoint("replication-sample-index-prepare", FamilyId="replication",
            Description="Explicit one-time index setup for the local ProducedArtifact sample replication scope. Creates a compound organization, SampleKind and LastUpdatedDate index only. No business-record writes, sync or watermark changes.")]
        [HttpPost("sample-index-prepare")]
        public async Task<InvokeResult<string>> PrepareSampleIndexAsync(CancellationToken ct=default)
        {
            if (!Local || Provider(ProducedArtifactReplicationProvider.Scope) is not ProducedArtifactReplicationProvider provider)
                return InvokeResult<string>.FromError("Configured replication organization and sample provider required.");
            await provider.EnsureIndexAsync(ct);
            return InvokeResult<string>.Create(ProducedArtifactSampleSelection.IndexName);
        }

        [McpEndpoint("replication-tracked-media-inventory", FamilyId="replication", DevOnly=true,
            Description="Read-only DEV inventory of committed objects referenced by tracked MediaResources. Reports counts, exact object sizes and missing source references; no bytes, bucket scans or writes.")]
        [HttpGet("tracked-media-inventory")]
        public async Task<InvokeResult<MediaTransferSummary>> TrackedMediaInventoryAsync(CancellationToken ct = default)
        {
            if (!Allowed(MediaRevisionReplication.Scope) || _tracking?.IsSource(Owner)!=true ||
                _mediaStats==null || Provider(MediaRevisionReplication.Scope) is not EntityBaseReplicationProvider provider)
                return InvokeResult<MediaTransferSummary>.FromError("Configured DEV tracked media source required.");
            var org=Organization(Owner);
            var candidates=await provider.TrackedInventoryAsync(MediaRevisionReplication.Scope,org,ct:ct);
            var rows=await provider.ReadTrackedRowsAsync(MediaRevisionReplication.Scope,org,candidates,ct);
            var described=await MediaRevisionReplication.DescribeAsync(rows,Owner,_mediaStats,ct);
            var result=MediaRevisionReplication.SourceSummary(described);
            result.SelectedResources=candidates.Count;
            var present=rows.Select(x=>x["_id"].AsString).ToHashSet(StringComparer.Ordinal);
            foreach (var missing in candidates.Select(x=>x["RecordId"].AsString).Where(id=>!present.Contains(id)))
                result.Failed[missing]="Tracked MediaResource record is missing.";
            return InvokeResult<MediaTransferSummary>.Create(result);
        }

        [McpEndpoint("replication-tracked-media-verify", FamilyId="replication", DevOnly=true,
            Description="Read-only DEV verification of one exact committed object belonging to a tracked MediaResource. Checks stored size, bytes and checksum, and reports diagnostic reason or content-type fallback. No bytes, URLs or writes.")]
        [HttpGet("tracked-media-verify")]
        public async Task<InvokeResult<MediaSourceVerificationResult>> VerifyTrackedMediaAsync(string resourceId,string key,CancellationToken ct=default)
        {
            if (!Allowed(MediaRevisionReplication.Scope) || _tracking?.IsSource(Owner)!=true ||
                _mediaStats==null || _mediaFiles==null ||
                Provider(MediaRevisionReplication.Scope) is not EntityBaseReplicationProvider provider)
                return InvokeResult<MediaSourceVerificationResult>.FromError("Configured DEV tracked media source required.");
            if (String.IsNullOrWhiteSpace(resourceId) || String.IsNullOrWhiteSpace(key))
                return InvokeResult<MediaSourceVerificationResult>.FromError("Tracked resource ID and committed key are required.");
            var rows=await provider.ReadIdsAsync(MediaRevisionReplication.Scope,Organization(Owner),new[]{resourceId},ct);
            var item=rows.Count==1 ? MediaRevisionReplication.Resolve(rows[0],key) : null;
            if (item==null) return InvokeResult<MediaSourceVerificationResult>.FromError("Tracked committed object not found.");
            var result=new MediaSourceVerificationResult { ResourceId=item.ResourceId,RevisionId=item.RevisionId,
                Key=item.Key,ExpectedSize=item.ExpectedSize };
            try
            {
                var read=await MediaRevisionReplication.ReadSourceAsync(item,Owner,_mediaStats,_mediaFiles,ct);
                result.Verified=true;
                result.VerifiedSize=read.Fingerprint.Size;
                result.ContentType=read.Fingerprint.ContentType;
                result.StorageContentTypeFallback=read.StorageContentTypeFallback;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (MediaSourceVerificationException ex) { result.Error=ex.Code + ": " + ex.Message; }
            catch (Exception ex) { result.Error="Source verification failed: " + ex.GetType().Name; }
            return InvokeResult<MediaSourceVerificationResult>.Create(result);
        }

        [McpEndpoint("replication-collections", FamilyId="replication", Description="Discover eligible DEV ApplicationData collection names for manifest approval. No record data or writes.")]
        [HttpGet("collections")]
        public async Task<InvokeResult<string[]>> CollectionsAsync(CancellationToken ct = default)
        {
            if (!Local || !Valid(Owner)) return InvokeResult<string[]>.FromError("Configure the local organization and role.");
            if (Dev) return InvokeResult<string[]>.Create(await DiscoverWithProvidersAsync(Database(),Organization(Owner),_providers,ct));
            if (signing == null || !Uri.TryCreate(_config["DefinitionRelease:DevBaseUrl"],UriKind.Absolute,out var root) ||
                root.Scheme != "https" || root.UserInfo.Length != 0)
                return InvokeResult<string[]>.FromError("Configure signed DEV access.");
            using var response = await FetchAsync(root,Discovery,ct);
            if (!response.IsSuccessStatusCode) return InvokeResult<string[]>.FromError("DEV discovery failed: HTTP " + (int)response.StatusCode);
            var batch = JsonConvert.DeserializeObject<ReplicationBatch>(await response.Content.ReadAsStringAsync(ct));
            if (batch?.Records == null || batch.Owner != Owner || batch.Collection != Discovery || batch.Count != batch.Records.Length)
                return InvokeResult<string[]>.FromError("Invalid DEV inventory.");
            return InvokeResult<string[]>.Create(batch.Records.Where(Eligible).Distinct().ToArray());
        }

        private readonly IApplicationDataStore _store;
        private readonly IWebHostEnvironment _environment;
        private readonly IApplicationDataStorageSettings _settings;
        private readonly IMongoStorageClientFactory _factory;
        private readonly ISignedServiceHttpClientSettings signing;
        private readonly ICollectionReplicationProvider[] _providers;
        private readonly TrackedReplicationEntities _tracking;
        private readonly IS3AdminRepo _mediaStats;
        private readonly ICloudFileStorageClient _mediaFiles;
        public CollectionReplicationController(IApplicationDataStore store, IWebHostEnvironment environment,
            IApplicationDataStorageSettings settings, IMongoStorageClientFactory factory, IConfiguration config,
            Microsoft.AspNetCore.Identity.UserManager<global::LagoVista.UserAdmin.Models.Users.AppUser> users,
            global::LagoVista.IoT.Logging.Loggers.IAdminLogger logger, ISignedServiceHttpClientSettings signing = null,
            IEnumerable<ICollectionReplicationProvider> providers = null, TrackedReplicationEntities tracking = null,
            IS3AdminRepo mediaStats = null, ICloudFileStorageClient mediaFiles = null)
            : base(users, logger)
        {
            this.signing = signing;
            _providers = providers?.ToArray() ?? Array.Empty<ICollectionReplicationProvider>();
            _tracking = tracking;
            _mediaStats = mediaStats;
            _mediaFiles = mediaFiles;
            _config = config;
            _store = store;
            _environment = environment;
            _settings = settings;
            _factory = factory;
        }

        private bool Dev => String.Equals(_environment.EnvironmentName, "DEV", StringComparison.OrdinalIgnoreCase)
            || String.Equals(_environment.EnvironmentName, "Development", StringComparison.OrdinalIgnoreCase);
        private bool Allowed(string collection) => Dev && Valid(Owner) && collection != null && Supported(collection);
        private Task<CollectionReplicationManifest> Load(string collection, CancellationToken ct) =>
            _store.GetAsync<CollectionReplicationManifest>(new StorageKey(ManifestId(collection), Target), ct);

        [HttpGet("history/{collection}")]
        public async Task<InvokeResult<RegistrySyncHistory>> HistoryAsync([FromRoute] string collection, CancellationToken ct = default)
        {
            if (!Local) return InvokeResult<RegistrySyncHistory>.FromError("Configure the local organization and role.");
            if (collection == null || !Eligible(collection))
                return InvokeResult<RegistrySyncHistory>.FromError("Collection unavailable.");
            var db = Database();
            var rows = await db.GetCollection<BsonDocument>("CollectionReplicationRun")
                .Find(new BsonDocument("Organization.Id",Target).Add("CollectionName",collection))
                .Sort(new BsonDocument("StartedUtc",-1)).Limit(100).ToListAsync(ct);
            var history = new RegistrySyncHistory { Runs = rows.Select(RegistrySyncRun.FromJournal).ToArray() };
            var ids = history.Runs.SelectMany(r=>r.Created.Concat(r.Updated).Concat(r.DestinationOnly).Concat(r.Failed.Keys))
                .Distinct().ToArray();
            if (ids.Length > 0 && !ProviderScope(collection))
            {
                var models = await db.GetCollection<BsonDocument>(collection)
                    .Find(new BsonDocument("Organization.Id",Target).Add("_id",new BsonDocument("$in",new BsonArray(ids))))
                    .Project<BsonDocument>(new BsonDocument("_id",1).Add("Definition.Name",1).Add("Name",1)).ToListAsync(ct);
                foreach (var model in models)
                    if (model.TryGetValue("Definition",out var def) && def.IsBsonDocument &&
                        def.AsBsonDocument.TryGetValue("Name",out var name) && name.IsString)
                        history.Names[model["_id"].AsString] = name.AsString;
                    else if (model.TryGetValue("Name",out var title) && title.IsString)
                        history.Names[model["_id"].AsString] = title.AsString;
            }
            return InvokeResult<RegistrySyncHistory>.Create(history);
        }

        [McpEndpoint("replication-manifest-list", FamilyId="replication", Description="List saved local ApplicationData manifests and sync status.")]
        [HttpGet("manifests")]
        public async Task<InvokeResult<List<CollectionReplicationManifest>>> ListAsync(CancellationToken ct = default)
        {
            if (!Local) return InvokeResult<List<CollectionReplicationManifest>>.FromError("Configure the local organization and role.");
            var items = new List<CollectionReplicationManifest>();
            var saved = await Database().GetCollection<BsonDocument>(nameof(CollectionReplicationManifest))
                .Find(new BsonDocument("Organization.Id",Target))
                .Project<BsonDocument>(new BsonDocument("CollectionName",1)).ToListAsync(ct);
            foreach (var name in saved.Select(row=>row.GetValue("CollectionName",BsonNull.Value))
                .Where(value=>value.IsString).Select(value=>value.AsString).Where(Eligible).Distinct())
            {
                var item = await Load(name, ct);
                if (item?.CollectionName == name)
                {
                    // Existing manifests predate these status fields. Recover actual applied
                    // timestamps from the retained journal, without changing the saved manifest.
                    if (!item.LastAppliedDate.HasValue)
                    {
                        var previous = await Database().GetCollection<BsonDocument>("CollectionReplicationRun")
                            .Find(new BsonDocument("Organization.Id",Target).Add("CollectionName",name)
                                .Add("Action",new BsonDocument("$nin",new BsonArray { "Check","Inventory" }))
                                .Add("$or",new BsonArray {
                                    new BsonDocument("Created.0",new BsonDocument("$exists",true)),
                                    new BsonDocument("Updated.0",new BsonDocument("$exists",true)) }))
                            .Sort(new BsonDocument("StartedUtc",-1)).Limit(1).FirstOrDefaultAsync(ct);
                        if (previous != null) item.LastAppliedDate = previous["StartedUtc"].AsBsonDateTime.ToUniversalTime();
                    }
                    items.Add(item);
                }
            }
            return InvokeResult<List<CollectionReplicationManifest>>.Create(items);
        }

        [McpEndpoint("replication-manifest-save", FamilyId="replication", Description="Create or update one local manifest using a name from replication-collections. Enabling the LIVE manifest approves manual replication. Supply explicit recordIds (empty for all scoped records) and enabled. All fields replicate. Updates require expectedVersion from ETag. ResetLastSyncDate forces full resync. No data replication.")]
        [HttpPost("manifests")]
        public async Task<InvokeResult<CollectionReplicationManifest>> SaveAsync([FromBody] ReplicationSettingsInput input, CancellationToken ct = default)
        {
            if (!Local || input?.CollectionName == null || !Supported(input.CollectionName) || input.RecordIds == null || input.RecordIds.Any(String.IsNullOrWhiteSpace))
                return InvokeResult<CollectionReplicationManifest>.FromError("Check approved DEV collection and explicit IDs.");
            var current = await Load(input.CollectionName, ct);
            if (current != null && current.CollectionName != input.CollectionName)
                return InvokeResult<CollectionReplicationManifest>.FromError("Manifest identity mismatch.");
            if (current == null ? !String.IsNullOrEmpty(input.ExpectedVersion) :
                String.IsNullOrEmpty(input.ExpectedVersion) || current.ETag != input.ExpectedVersion)
                return InvokeResult<CollectionReplicationManifest>.FromError("Manifest version changed. Reload before saving.");
            if (current == null || (input.Enabled && !current.Enabled))
            {
                var available = await CollectionsAsync(ct);
                if (!available.Successful || !available.Result.Contains(input.CollectionName,StringComparer.Ordinal))
                    return InvokeResult<CollectionReplicationManifest>.FromError("Collection missing from scoped DEV inventory. Refresh discovery.");
            }
            var item = current ?? new CollectionReplicationManifest
            {
                Id = NormalizedId32.Parse(ManifestId(input.CollectionName)),
                Organization = EntityHeader.Create(Target, _config[Dev ? "DefinitionRelease:DevOrganizationName" : "DefinitionRelease:LiveOrganizationName"] ?? "Software Logistics"), CollectionName = input.CollectionName
            };
            var scopeChanged = !item.RecordIds.ToHashSet().SetEquals(input.RecordIds);
            if (input.ResetLastSyncDate || scopeChanged)
                item.LastSyncDate = null;
            if (scopeChanged)
            {
                item.LastCheckedDate = null;
                item.DevRecordCount = null;
                item.LiveRecordCount = null;
            }
            if (input.DisplayName != null)
                item.DisplayName = input.DisplayName.Trim();
            item.Enabled = input.Enabled;
            item.AutoSyncEnabled = input.AutoSyncEnabled ?? item.AutoSyncEnabled;
            item.SyncOrder = input.SyncOrder ?? item.SyncOrder;
            item.RecordIds = input.RecordIds;
            item.ExcludedFields = Array.Empty<string>();
            if (current == null) await _store.InsertAsync(item, ct);
            else await _store.UpdateAsync(item, ct);
            return InvokeResult<CollectionReplicationManifest>.Create(item);
        }

        protected virtual IMongoDatabase Database() => _factory.GetDatabase(_settings.BuildConnectionString(), _settings.DatabaseName);

        // The legacy raw client export is retired; full business records (which may
        // contain environment credentials until migrated) travel only over the signed peer route.
        [McpEndpoint("replication-source-read", FamilyId="replication", DevOnly=true, Description="Legacy raw export is retired. Use source inventory or signed pull preview; complete record export is server-to-server only.")]
        [HttpGet("source/{collection}")]
        public Task<InvokeResult<string[]>> ReadAsync([FromRoute] string collection, [FromQuery] DateTimeOffset? lastUpdatedDate = null, CancellationToken ct = default) =>
            Task.FromResult(InvokeResult<string[]>.FromError("Full records are exported only by signed server-to-server replication. Use source inventory or signed pull preview."));

        [McpEndpoint("replication-source-inventory", FamilyId="replication", DevOnly=true, Description="Full scoped DEV ID and LastUpdatedDate inventory. Never filtered by the sync watermark.")]
        [HttpGet("inventory/{collection}")]
        public async Task<InvokeResult<string[]>> InventoryAsync([FromRoute] string collection, CancellationToken ct = default)
        {
            if (!Allowed(collection)) return InvokeResult<string[]>.FromError("Collection unavailable.");
            var provider = Provider(collection);
            if (provider is EntityBaseReplicationProvider tracked && EntityBaseReplicationProvider.IsTracked(collection))
            {
                var inventory = await tracked.TrackedInventoryAsync(collection, Organization(Owner), ct: ct);
                return InvokeResult<string[]>.Create(inventory.Select(row => new BsonDocument("_id", row["RecordId"])
                    .Add("LastUpdatedDate", row["LastUpdatedDate"]).ToJson()).ToArray());
            }
            var rows = provider == null
                ? (IReadOnlyList<BsonDocument>)await Database().GetCollection<BsonDocument>(collection)
                    .Find(new BsonDocument("Organization.Id", Owner))
                    .Project<BsonDocument>(new BsonDocument("_id", 1).Add("LastUpdatedDate", 1)).ToListAsync(ct)
                : (await provider.ReadAsync(collection, Organization(Owner), true, ct))
                    .Select(row=>new BsonDocument("_id",row["_id"]).Add("LastUpdatedDate",row.GetValue("LastUpdatedDate",BsonNull.Value))).ToArray();
            return InvokeResult<string[]>.Create(rows.Select(row => row.ToJson()).ToArray());
        }

        [McpEndpoint("replication-tracked-bootstrap", FamilyId="replication", DevOnly=true,
            Description="Explicit DEV-only tracking index bootstrap or repair for a selected existing EntityBase or product-catalog root scope. Writes tracking records only; returns selected IDs and missing references, never raw business records or media bytes.")]
        [HttpPost("tracked-bootstrap")]
        public async Task<InvokeResult<MediaTrackingResult>> BootstrapTrackedAsync([FromBody] TrackedReplicationBootstrapInput input, CancellationToken ct = default)
        {
            if (!Allowed(input?.CollectionName) || _tracking?.IsSource(Owner) != true ||
                input.RecordIds == null || input.RecordIds.Any(String.IsNullOrWhiteSpace) ||
                EntityBaseReplicationProvider.IsTracked(input.CollectionName))
                return InvokeResult<MediaTrackingResult>.FromError("Select a DEV source root collection and explicit scope.");
            var provider = Provider(input.CollectionName);
            if (provider == null) return InvokeResult<MediaTrackingResult>.FromError("Choose an EntityBase or product catalog root scope.");
            var org = Organization(Owner);
            var rows = input.RecordIds.Length == 0 ? await provider.ReadAsync(input.CollectionName, org, true, ct) :
                await provider.ReadIdsAsync(input.CollectionName, org, input.RecordIds, ct);
            var result = new MediaTrackingResult();
            foreach (var row in rows)
            {
                var payload = row.GetValue("Payload", BsonNull.Value);
                if (!payload.IsBsonDocument && !payload.IsString) continue;
                var root = payload.IsBsonDocument ? payload.AsBsonDocument : BsonDocument.Parse(payload.AsString);
                result.Merge(await _tracking.RegisterAttachmentsAsync(Owner, root, ct));
            }
            if (input.Repair)
            {
                foreach (var id in result.Media)
                    await _tracking.TouchAsync(Owner, TrackedReplicationEntities.EntityBase, TrackedReplicationEntities.MediaResource, id, ct);
                foreach (var id in result.Libraries)
                    await _tracking.TouchAsync(Owner, TrackedReplicationEntities.EntityBase, TrackedReplicationEntities.MediaLibrary, id, ct);
            }
            return InvokeResult<MediaTrackingResult>.Create(result);
        }

        [McpEndpoint("replication-preview", FamilyId="replication", DevOnly=true, Description="Compare enabled manifest to a complete supplied DEV snapshot (destinationJson array of BSON JSON strings with DEV ownership, [] for empty). No writes or watermark changes. Selection is based on LastUpdatedDate.")]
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
            var provider = Provider(input.CollectionName);
            var since = manifest.LastSyncDate.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(manifest.LastSyncDate.Value,DateTimeKind.Utc)) : DateDrivenReplication.Epoch;
            var until = DateDrivenReplication.CaptureSourceTime();
            var source = provider == null
                ? (IReadOnlyList<BsonDocument>)await Database().GetCollection<BsonDocument>(input.CollectionName)
                    .Find(DateDrivenReplication.And(MongoApplicationDataReplication.Scope(Owner,manifest.RecordIds),
                        DateDrivenReplication.Window(since,until))).ToListAsync(ct)
                : await provider.ReadChangesAsync(input.CollectionName,Organization(Owner),since,until,ct);
            return InvokeResult<ReplicationPreview>.Create(await CompareAsync(manifest, source, destination, ct, Owner, Owner, provider));
        }

        [McpEndpoint("replication-destination-preview", FamilyId="replication",
            Description="Read-only full collection comparison. Supply complete DEV replication-source-read JSON strings and the scoped source inventory count. Compares with configured local Software Logistics records, returns only IDs. Never use incremental input.")]
        [HttpPost("destination-preview")]
        public async Task<InvokeResult<ReplicationPreview>> DestinationPreviewAsync([FromBody] DestinationPreviewInput input, CancellationToken ct = default)
        {
            if (!Local || !Valid(Owner)) return InvokeResult<ReplicationPreview>.FromError("Configure organization mapping.");
            var target = Target;
            if (String.IsNullOrWhiteSpace(target) || !Guid.TryParseExact(target, "N", out var parsed) || parsed == Guid.Empty)
                return InvokeResult<ReplicationPreview>.FromError("A verified destination Software Logistics organization ID must be configured.");
            if (input?.CollectionName == null || !Supported(input.CollectionName) ||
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
            var provider = Provider(input.CollectionName);
            var local = provider == null
                ? await MongoApplicationDataReplication.ReadSourceAsync(Database(), target, scope.Scope(), ct)
                : await provider.ReadAsync(input.CollectionName, Organization(target), false, ct);
            if (provider != null) await provider.ValidateAsync(input.CollectionName, Organization(target), source, local, ct);
            var preview = await CompareAsync(scope, source, local, ct, target, Owner, provider);
            preview.Destination = provider == null ? "Local ApplicationData" : provider is EntityBaseReplicationProvider ? "Local EntityBase" : provider is ProducedArtifactReplicationProvider ? "Local ProducedArtifact samples" : "Local product catalog";
            return InvokeResult<ReplicationPreview>.Create(preview);
        }

        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect=false });

        [McpEndpoint("replication-pull-preview", FamilyId="replication", Description="Coordinator only. Pull DEV records updated since the manifest watermark. Returns IDs only. No writes.")]
        [HttpGet("pull-preview/{collection}")]
        public async Task<InvokeResult<ReplicationPreview>> PullAsync([FromRoute] string collection,
            CancellationToken ct = default)
        {
            return await PullCoreAsync(collection, null, ct);
        }

        [McpEndpoint("replication-manual-sync", FamilyId="replication", Description="Coordinator only. Execute one explicitly confirmed saved manifest using the preview token and manifest version. Writes destination records; requires operator approval.")]
        [HttpPost("sync/{collection}")]
        public async Task<InvokeResult<ReplicationPreview>> SyncAsync([FromRoute] string collection, [FromBody] SyncConfirmation confirmation, CancellationToken ct = default)
        {
            if (!Coordinator || String.IsNullOrWhiteSpace(confirmation?.ExpectedVersion) ||
                String.IsNullOrWhiteSpace(confirmation.PreviewToken))
                return InvokeResult<ReplicationPreview>.FromError("Coordinator and confirmed preview required.");
            return await PullCoreAsync(collection, confirmation, ct);
        }

        // Unlike the existing stateless preview endpoint, this explicit UI action
        // records a check in the local manifest and journal. No business records are written.
        [HttpPost("check/{collection}")]
        public async Task<InvokeResult<ReplicationPreview>> CheckAsync([FromRoute] string collection, CancellationToken ct = default)
        {
            if (!Dev) return await PullCoreAsync(collection, null, ct, recordCheck:true);
            if (!Local || !Allowed(collection))
                return InvokeResult<ReplicationPreview>.FromError("Collection unavailable.");
            var manifest = await Load(collection, ct);
            if (manifest == null || manifest.CollectionName != collection)
                return InvokeResult<ReplicationPreview>.FromError("Matching manifest required.");
            var provider = Provider(collection);
            var count = provider == null
                ? (int)await Database().GetCollection<BsonDocument>(collection).CountDocumentsAsync(
                    MongoApplicationDataReplication.Scope(Owner,manifest.RecordIds),cancellationToken:ct)
                : await CountProviderScopeAsync(provider,collection,Organization(Owner),manifest.RecordIds,ct);
            var preview = new ReplicationPreview { Destination="DEV inventory", DevRecordCount=count, PotentialConflicts=Array.Empty<string>() };
            await RecordCheckAsync(manifest,preview,"Inventory",ct);
            return InvokeResult<ReplicationPreview>.Create(preview);
        }

        private async Task RecordCheckAsync(CollectionReplicationManifest manifest, ReplicationPreview preview, string action, CancellationToken ct)
        {
            var started = DateTime.UtcNow;
            manifest.LastCheckedDate = started;
            manifest.DevRecordCount = preview.DevRecordCount;
            manifest.LiveRecordCount = preview.LiveRecordCount;
            await _store.UpdateAsync(manifest,ct);
            await JournalAsync(manifest,preview,action,started,ct);
            preview.ManifestVersion = manifest.ETag;
        }

        private async Task JournalAsync(CollectionReplicationManifest manifest, ReplicationPreview preview, string action, DateTime started, CancellationToken ct, string remediationId = null, string remediationToken = null)
        {
            var comparison = preview.Comparison;
            var owner = new BsonDocument("Id",Target).Add("Text",manifest.Organization.Text);
            var journal = Database().GetCollection<BsonDocument>("CollectionReplicationRun");
            await journal.InsertOneAsync(new BsonDocument("Organization",owner)
                .Add("CollectionName",manifest.CollectionName).Add("StartedUtc",started).Add("Action",action)
                .Add("RemediationId",remediationId==null ? (BsonValue)BsonNull.Value : new BsonString(remediationId))
                .Add("RemediationToken",remediationToken==null ? (BsonValue)BsonNull.Value : new BsonString(remediationToken))
                .Add("OperatorId",remediationId==null ? (BsonValue)BsonNull.Value : new BsonString(UserEntityHeader.Id))
                .Add("SourceTimestamp", preview.SourceTimestamp.HasValue ? new BsonDateTime(preview.SourceTimestamp.Value.UtcDateTime) : (BsonValue)BsonNull.Value)
                .Add("DevRecordCount",preview.DevRecordCount.HasValue ? new BsonInt32(preview.DevRecordCount.Value) : (BsonValue)BsonNull.Value)
                .Add("LiveRecordCount",preview.LiveRecordCount.HasValue ? new BsonInt32(preview.LiveRecordCount.Value) : (BsonValue)BsonNull.Value)
                .Add("Created",new BsonArray(comparison?.Created ?? new List<string>()))
                .Add("Updated",new BsonArray(comparison?.Updated ?? new List<string>()))
                .Add("Unchanged",comparison?.Unchanged.Count ?? 0)
                .Add("DestinationOnly",new BsonArray(comparison?.DestinationOnly ?? new List<string>()))
                .Add("PotentialConflicts",new BsonArray(preview.PotentialConflicts ?? Array.Empty<string>()))
                .Add("Failed",new BsonArray((comparison?.Failed ?? new Dictionary<string,string>())
                    .Select(x=>new BsonDocument("Id",x.Key).Add("Reason",x.Value))))
                .Add("MediaTransfer",preview.MediaTransfer==null ? (BsonValue)BsonNull.Value : preview.MediaTransfer.ToBsonDocument()),
                cancellationToken:ct);
            await journal.DeleteManyAsync(new BsonDocument("Organization.Id",Target).Add("CollectionName",manifest.CollectionName)
                .Add("StartedUtc",new BsonDocument("$lt",started.AddMonths(-6))),ct);
        }

        private async Task<InvokeResult<ReplicationPreview>> PullCoreAsync(string collection, SyncConfirmation confirmation, CancellationToken ct, bool recordCheck = false)
        {
            if (signing == null || !Coordinator || !Local || !Valid(Owner) || collection == null || !Supported(collection) ||
                !Uri.TryCreate(_config["DefinitionRelease:DevBaseUrl"], UriKind.Absolute, out var root) ||
                root.Scheme != "https" || root.UserInfo.Length != 0)
                return InvokeResult<ReplicationPreview>.FromError("Configured coordinator, DEV HTTPS endpoint and approved collection required.");
            var manifest = await Load(collection, ct);
            if (manifest == null || !manifest.Enabled || manifest.CollectionName != collection)
                return InvokeResult<ReplicationPreview>.FromError("Enabled matching manifest required.");
            var since = manifest.LastSyncDate.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(manifest.LastSyncDate.Value, DateTimeKind.Utc))
                : DateDrivenReplication.Epoch;
            using (var response = await FetchAsync(root,collection,ct,since,manifest.RecordIds))
            {
                if (!response.IsSuccessStatusCode)
                    return InvokeResult<ReplicationPreview>.FromError("DEV export failed: HTTP " + (int)response.StatusCode);
                var batch = JsonConvert.DeserializeObject<ReplicationBatch>(await response.Content.ReadAsStringAsync(ct));
                if (batch?.Records == null || batch.Collection != collection || batch.Owner != Owner ||
                    batch.Count != batch.Records.Length || !batch.SourceTimestamp.HasValue ||
                    batch.SourceTimestamp.Value < since || !batch.TotalCount.HasValue || batch.TotalCount.Value < batch.Count)
                    return InvokeResult<ReplicationPreview>.FromError("Incomplete or mismatched date-driven DEV export.");
                if (EntityBaseReplicationProvider.IsTracked(collection) && (batch.ScopedRecordIds == null ||
                    batch.ScopedRecordIds.Distinct(StringComparer.Ordinal).Count() != batch.TotalCount ||
                    batch.ScopedRecordIds.Any(String.IsNullOrWhiteSpace)))
                    return InvokeResult<ReplicationPreview>.FromError("Invalid tracked DEV scope.");
                var source = batch.Records.Select(x=>BsonDocument.Parse(x)).ToArray();
                var ids = manifest.RecordIds.ToHashSet();
                if (source.Any(x=>x["Organization"]["Id"] != Owner || !x["_id"].IsString ||
                    (ids.Count > 0 && !ids.Contains(x["_id"].AsString)) ||
                    (batch.ScopedRecordIds != null && !batch.ScopedRecordIds.Contains(x["_id"].AsString)) ||
                    DateDrivenReplication.Timestamp(x) < since || DateDrivenReplication.Timestamp(x) >= batch.SourceTimestamp.Value) ||
                    source.Select(x=>x["_id"]).Distinct().Count()!=source.Length)
                    return InvokeResult<ReplicationPreview>.FromError("Invalid source identity or date window.");
                var db = Database();
                var filter = MongoApplicationDataReplication.Scope(Target, manifest.RecordIds);
                var provider = Provider(collection);
                var incomingIds = source.Select(x=>x["_id"].AsString).ToArray();
                var local = provider == null
                    ? (IReadOnlyList<BsonDocument>)await db.GetCollection<BsonDocument>(collection)
                        .Find(DateDrivenReplication.And(filter, DateDrivenReplication.Ids(incomingIds)))
                        .Project<BsonDocument>(new BsonDocument("_id",1)).ToListAsync(ct)
                    : await provider.ReadIdsAsync(collection, Organization(Target), incomingIds, ct);
                if (provider != null) await provider.ValidateAsync(collection, Organization(Target), source, local, ct);
                MediaTransferPlan mediaPlan=null;
                if (collection==MediaRevisionReplication.Scope || collection==ProducedArtifactReplicationProvider.Scope)
                {
                    if (_mediaStats==null || _mediaFiles==null ||
                        !MediaRevisionReplication.MatchesSelection(source,batch.MediaRecords,collection))
                        return InvokeResult<ReplicationPreview>.FromError("Incomplete immutable object export; update both hosts.");
                    mediaPlan=await MediaRevisionReplication.PreviewAsync(batch.MediaRecords,Target,_mediaStats,ct,collection);
                    foreach (var missing in batch.MissingTrackedIds ?? Array.Empty<string>())
                        mediaPlan.Summary.Failed[missing]="Tracked MediaResource source record is missing.";
                }
                var preview = new ReplicationPreview {
                    Comparison = DateDrivenReplication.Plan(collection,source,local),
                    PotentialConflicts = Array.Empty<string>(),
                    DevRecordCount = batch.TotalCount,
                    SourceTimestamp = batch.SourceTimestamp,
                    MissingTrackedIds = batch.MissingTrackedIds,
                    MediaTransfer = mediaPlan?.Summary,
                    LiveRecordCount = provider is EntityBaseReplicationProvider trackedProvider && EntityBaseReplicationProvider.IsTracked(collection)
                        ? await trackedProvider.CountIdsAsync(collection, Organization(Target), batch.ScopedRecordIds, ct)
                        : provider == null
                            ? (int)await db.GetCollection<BsonDocument>(collection).CountDocumentsAsync(filter,cancellationToken:ct)
                            : await CountProviderScopeAsync(provider,collection,Organization(Target),manifest.RecordIds,ct)
                };
                preview.Destination = provider == null ? "Local ApplicationData (signed DEV pull)" : provider is EntityBaseReplicationProvider ? "Local EntityBase (signed DEV pull)" : provider is ProducedArtifactReplicationProvider ? "Local ProducedArtifact samples (signed DEV pull)" : "Local product catalog (signed DEV pull)";
                if (confirmation == null && recordCheck)
                    await RecordCheckAsync(manifest,preview,"Check",ct);
                preview.ManifestVersion = manifest.ETag;
                preview.PreviewToken = SnapshotToken(manifest, source, local);
                if (confirmation == null) return InvokeResult<ReplicationPreview>.Create(preview);
                if (confirmation.ExpectedVersion != manifest.ETag || confirmation.PreviewToken != preview.PreviewToken)
                    return InvokeResult<ReplicationPreview>.FromError("Preview changed. Refresh and review.");
                var started = DateTime.UtcNow;
                manifest.LastSyncAttemptDate = started;
                await _store.UpdateAsync(manifest,ct);
                // The verified media path copies and verifies required objects before applying metadata.
                // Failed resources are omitted from the write set and returned as normal sync failures.
                var applied = mediaPlan!=null
                    ? await mediaPlan.ApplyAsync(_mediaFiles,(item,bytes,token)=>FetchMediaAsync(root,item,bytes,token,collection),
                        provider,Organization(Target),(_scheduledUser ?? UserEntityHeader),source,local,ct)
                    : provider == null
                        ? await DateDrivenReplication.ApplyAsync(collection,db.GetCollection<BsonDocument>(collection),filter,source,
                            DateDrivenReplication.Header(Organization(Target)),DateDrivenReplication.Header((_scheduledUser ?? UserEntityHeader)),ct)
                        : await provider.ApplyAsync(collection, Organization(Target), (_scheduledUser ?? UserEntityHeader), source, local, preview.Comparison, ct);
                if (EntityBaseReplicationProvider.IsTracked(collection))
                    foreach (var missing in batch.MissingTrackedIds ?? Array.Empty<string>())
                        applied.Failed[missing]="Tracked source record is missing.";
                preview.Comparison = applied;
                preview.PreviewToken = null;
                preview.LiveRecordCount = applied.Failed.Count == 0
                    ? (provider is EntityBaseReplicationProvider trackedDestination && EntityBaseReplicationProvider.IsTracked(collection)
                        ? await trackedDestination.CountIdsAsync(collection, Organization(Target), batch.ScopedRecordIds, ct)
                        : provider == null ? (int)await db.GetCollection<BsonDocument>(collection).CountDocumentsAsync(filter,cancellationToken:ct)
                            : await CountProviderScopeAsync(provider,collection,Organization(Target),manifest.RecordIds,ct))
                    : (int?)null;
                manifest.DevRecordCount = preview.DevRecordCount;
                manifest.LiveRecordCount = preview.LiveRecordCount;
                if (applied.Created.Count + applied.Updated.Count > 0) manifest.LastAppliedDate = started;
                if (applied.Failed.Count == 0)
                {
                    if (!manifest.LastSyncDate.HasValue) manifest.LastFullReconciliationDate = batch.SourceTimestamp.Value.UtcDateTime;
                    manifest.LastSyncDate = batch.SourceTimestamp.Value.UtcDateTime;
                }
                await JournalAsync(manifest,preview,_scheduledUser == null ? "Sync" : "Auto-Sync",started,ct);
                await _store.UpdateAsync(manifest,ct);
                preview.ManifestVersion = manifest.ETag;
                return InvokeResult<ReplicationPreview>.Create(preview);
            }
        }

        [NonAction]
        public static string SnapshotToken(CollectionReplicationManifest manifest, IEnumerable<BsonDocument> source,
            IEnumerable<BsonDocument> destination)
        {
            var ids = manifest.RecordIds.ToHashSet();
            var data = new BsonDocument("version",manifest.ETag).Add("collection",manifest.CollectionName ?? "")
                .Add("source",new BsonArray(source.Where(x=>ids.Count==0 || ids.Contains(x["_id"].AsString)).OrderBy(x=>x["_id"].AsString,StringComparer.Ordinal)
                    .Select(x=>new BsonDocument("_id",x["_id"]).Add("LastUpdatedDate",new BsonDateTime(DateDrivenReplication.Timestamp(x).UtcDateTime)))))
                .Add("destination",new BsonArray(destination.Select(x=>x["_id"].AsString).OrderBy(x=>x,StringComparer.Ordinal)));
            using var hash = System.Security.Cryptography.SHA256.Create();
            return Convert.ToBase64String(hash.ComputeHash(data.ToBson()));
        }

        [NonAction]
        public static Task<ReplicationPreview> CompareAsync(CollectionReplicationManifest manifest,
            IReadOnlyList<BsonDocument> source, IReadOnlyList<BsonDocument> destination, CancellationToken ct, string target, string sourceOwner,
            ICollectionReplicationProvider provider = null)
        {
            var since = manifest.LastSyncDate.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(manifest.LastSyncDate.Value, DateTimeKind.Utc))
                : DateDrivenReplication.Epoch;
            var ids = manifest.RecordIds.ToHashSet();
            var selected = source.Where(row => row["Organization"]["Id"] == sourceOwner &&
                (ids.Count == 0 || ids.Contains(row["_id"].AsString)) && DateDrivenReplication.Timestamp(row) >= since);
            var local = destination.Where(row=>row["Organization"]["Id"] == target);
            return Task.FromResult(new ReplicationPreview { Comparison = DateDrivenReplication.Plan(manifest.CollectionName,selected,local),
                PotentialConflicts = Array.Empty<string>() });
        }
    }

    public sealed class ReplicationBatch
    {
        public string Collection { get; set; }
        public string Owner { get; set; }
        public int? Count { get; set; }
        public int? TotalCount { get; set; }
        public DateTimeOffset? SourceTimestamp { get; set; }
        public string[] Records { get; set; }
        public string[] ScopedRecordIds { get; set; }
        public MediaRevisionRecord[] MediaRecords { get; set; }
        public string[] MissingTrackedIds { get; set; }
    }

    [ApiController, RequireSignedRequest]
    public sealed partial class CollectionReplicationExportController : ControllerBase
    {
        [HttpGet("api/collection-replication/export/{collection}")]
        public async Task<IActionResult> ExportAsync(string collection, [FromServices] IConfiguration config,
            [FromServices] IWebHostEnvironment env, [FromServices] ISignedRequestPublicKeySetStore keys,
            [FromServices] IMongoStorageClientFactory factory, [FromServices] IApplicationDataStorageSettings settings,
            [FromServices] IEnumerable<ICollectionReplicationProvider> providers, [FromServices] IS3AdminRepo mediaStorage, CancellationToken ct,
            [FromQuery] DateTimeOffset? since = null, [FromQuery] string[] recordIds = null)
        {
            var section = config.GetSection("DefinitionRelease");
            var owner = section["DevOrganizationId"];
            if (!(String.Equals(env.EnvironmentName,"DEV",StringComparison.OrdinalIgnoreCase) ||
                String.Equals(env.EnvironmentName,"Development",StringComparison.OrdinalIgnoreCase)) ||
                !String.Equals(section["Mode"],"Exporter",StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(owner,"N",out var id) || id == Guid.Empty ||
                (collection != CollectionReplicationController.Discovery && !CollectionReplicationController.Eligible(collection)) ||
                !Authorized(keys,section,Request.Headers[SignedRequestHeaders.AppKey].ToString(),
                    Request.Headers[SignedRequestHeaders.SigningKeyId].ToString(),Request.Headers[SignedRequestHeaders.SignatureAlgorithm].ToString()))
                return StatusCode(403);
            var db = factory.GetDatabase(settings.BuildConnectionString(),settings.DatabaseName);
            var org = EntityHeader.Create(owner, section["DevOrganizationName"] ?? "Software Logistics");
            var registered = providers?.ToArray() ?? Array.Empty<ICollectionReplicationProvider>();
            if (collection == CollectionReplicationController.Discovery)
            {
                var names = await CollectionReplicationController.DiscoverWithProvidersAsync(db,org,registered,ct);
                return Ok(new ReplicationBatch { Collection=collection, Owner=owner, Count=names.Length, Records=names });
            }
            // Old coordinators cannot safely interpret the complete-record protocol.
            if (!since.HasValue) return StatusCode(409, "Date-driven coordinator upgrade required.");
            var until = DateDrivenReplication.CaptureSourceTime();
            if (since.Value > until) return StatusCode(409, "Source clock precedes stored watermark.");
            var provider = registered.SingleOrDefault(p=>p.Handles(collection));
            if (CollectionReplicationController.ProviderScope(collection) && provider == null) return StatusCode(403);
            if (provider is EntityBaseReplicationProvider tracked && EntityBaseReplicationProvider.IsTracked(collection))
            {
                // Read only the small indexed scope and date-selected entity documents; no root or media scan.
                var inventory = await tracked.TrackedInventoryAsync(collection, org, recordIds, ct: ct);
                var candidates = await tracked.TrackedInventoryAsync(collection, org, recordIds, since.Value, until, ct);
                var scopeIds = inventory.Select(row => row["RecordId"].AsString).ToArray();
                // A concurrent registration after inventory must be reflected in the count and scope.
                scopeIds = scopeIds.Union(candidates.Select(row => row["RecordId"].AsString), StringComparer.Ordinal).ToArray();
                var selected = await tracked.ReadTrackedRowsAsync(collection, org, candidates, ct);
                var present = selected.Select(row => row["_id"].AsString).ToHashSet();
                var missing = candidates.Select(row => row["RecordId"].AsString).Where(id => !present.Contains(id)).ToArray();
                var settingsJson = new JsonWriterSettings { OutputMode = JsonOutputMode.CanonicalExtendedJson };
                return Ok(new ReplicationBatch { Collection = collection, Owner = owner, Count = selected.Count,
                    TotalCount = scopeIds.Length, ScopedRecordIds = scopeIds, MissingTrackedIds = missing,
                    MediaRecords = collection==MediaRevisionReplication.Scope
                        ? await MediaRevisionReplication.DescribeAsync(selected,owner,mediaStorage,ct) : null,
                    SourceTimestamp = until, Records = selected.Select(row => row.ToJson(settingsJson)).ToArray() });
            }
            var filter = MongoApplicationDataReplication.Scope(owner,recordIds);
            var selectedProviderRows = provider != null && recordIds?.Length > 0
                ? await provider.ReadIdsAsync(collection,org,recordIds,ct) : null;
            var rows = provider == null
                ? (IReadOnlyList<BsonDocument>)await db.GetCollection<BsonDocument>(collection)
                    .Find(DateDrivenReplication.And(filter,DateDrivenReplication.Window(since.Value,until))).ToListAsync(ct)
                : selectedProviderRows != null
                    ? selectedProviderRows.Where(row => DateDrivenReplication.Timestamp(row) >= since.Value &&
                        DateDrivenReplication.Timestamp(row) < until).ToArray()
                    : await provider.ReadChangesAsync(collection,org,since.Value,until,ct);
            var total = provider == null
                ? (int)await db.GetCollection<BsonDocument>(collection).CountDocumentsAsync(filter,cancellationToken:ct)
                : selectedProviderRows?.Count ?? await provider.CountAsync(collection,org,ct);
            var json = new JsonWriterSettings { OutputMode=JsonOutputMode.CanonicalExtendedJson };
            return Ok(new ReplicationBatch { Collection=collection, Owner=owner, Count=rows.Count, TotalCount=total,
                SourceTimestamp=until, Records=rows.Select(x=>x.ToJson(json)).ToArray(),
                MediaRecords=collection==ProducedArtifactReplicationProvider.Scope
                    ? await MediaRevisionReplication.DescribeAsync(rows,owner,mediaStorage,ct,collection) : null });
        }

        // Signed peer only: the key is not an authority. Resolve it from the tracked source record
        // and its committed revision metadata before touching the fixed organization's bucket.
        [HttpGet("api/collection-replication/media-object/{resourceId}")]
        public async Task<IActionResult> MediaObjectAsync(string resourceId,[FromQuery] string key,[FromQuery] bool fingerprintOnly,
            [FromServices] IConfiguration config,[FromServices] IWebHostEnvironment env,
            [FromServices] ISignedRequestPublicKeySetStore keys,[FromServices] IEnumerable<ICollectionReplicationProvider> providers,
            [FromServices] IS3AdminRepo stats,[FromServices] ICloudFileStorageClient files,CancellationToken ct,
            [FromQuery] string scope=MediaRevisionReplication.Scope)
        {
            var section=config.GetSection("DefinitionRelease");
            var owner=section["DevOrganizationId"];
            if (!(String.Equals(env.EnvironmentName,"DEV",StringComparison.OrdinalIgnoreCase) ||
                String.Equals(env.EnvironmentName,"Development",StringComparison.OrdinalIgnoreCase)) ||
                !String.Equals(section["Mode"],"Exporter",StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(owner,"N",out var orgId) || orgId==Guid.Empty ||
                !Authorized(keys,section,Request.Headers[SignedRequestHeaders.AppKey].ToString(),
                    Request.Headers[SignedRequestHeaders.SigningKeyId].ToString(),Request.Headers[SignedRequestHeaders.SignatureAlgorithm].ToString()))
                return StatusCode(403);
            if (String.IsNullOrWhiteSpace(resourceId) || String.IsNullOrWhiteSpace(key)) return BadRequest();
            if (scope!=MediaRevisionReplication.Scope && scope!=ProducedArtifactReplicationProvider.Scope)
                return StatusCode(403);
            var provider=providers.SingleOrDefault(p=>p.Handles(scope));
            if (provider==null || (scope==MediaRevisionReplication.Scope && provider is not EntityBaseReplicationProvider) ||
                (scope==ProducedArtifactReplicationProvider.Scope && provider is not ProducedArtifactReplicationProvider))
                return StatusCode(403);
            var org=EntityHeader.Create(owner,section["DevOrganizationName"] ?? "Software Logistics");
            var rows=await provider.ReadIdsAsync(scope,org,new[]{resourceId},ct);
            if (rows.Count!=1) return NotFound();
            var item=scope==ProducedArtifactReplicationProvider.Scope
                ? ProducedArtifactRevisionReplication.Resolve(rows[0],key) : MediaRevisionReplication.Resolve(rows[0],key);
            if (item==null) return NotFound();
            try
            {
                var read=await MediaRevisionReplication.ReadSourceAsync(item,owner,stats,files,ct,scope);
                if (fingerprintOnly) return Ok(read.Fingerprint);
                Response.Headers[MediaRevisionReplication.HashHeader]=read.Fingerprint.Sha256;
                return File(read.Bytes,String.IsNullOrWhiteSpace(read.Fingerprint.ContentType) ? "application/octet-stream" : read.Fingerprint.ContentType);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (MediaSourceVerificationException ex)
            {
                Response.Headers[MediaRevisionReplication.ErrorHeader]=ex.Code;
                return StatusCode(409,ex.Message);
            }
            catch (Exception)
            {
                Response.Headers[MediaRevisionReplication.ErrorHeader]="source-error";
                return StatusCode(409,"Source media object could not be exported.");
            }
        }

        private static bool Authorized(ISignedRequestPublicKeySetStore keys,IConfiguration section,string appKey,string signingKeyId,string algorithm)
        {
            if (String.IsNullOrWhiteSpace(appKey) ||
                String.IsNullOrWhiteSpace(signingKeyId) ||
                String.IsNullOrWhiteSpace(algorithm)) return false;

            var matches = keys.Current?.Keys?.Where(key => key != null &&
                String.Equals(key.AppKey, appKey, StringComparison.OrdinalIgnoreCase) &&
                String.Equals(key.KeyId, signingKeyId, StringComparison.OrdinalIgnoreCase) &&
                String.Equals(SignedRequestSignatureAlgorithms.Normalize(key.Algorithm),
                    SignedRequestSignatureAlgorithms.Normalize(algorithm), StringComparison.OrdinalIgnoreCase))
                .Take(2).ToList();
            if (matches?.Count != 1) return false;


            return String.Equals(matches[0].SourceEnvironment,"live",StringComparison.OrdinalIgnoreCase) &&
                new[] {"","2"}.Any(suffix=>section["AllowedCallerAppKey"+suffix]==appKey &&
                    String.Equals(section["AllowedCallerEnvironment"+suffix],"live",StringComparison.OrdinalIgnoreCase));
        }
    }
}
