using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.Core;
using LagoVista.Core.Interfaces;
using LagoVista.Core.Models;
using LagoVista.Core.Security;
using LagoVista.Core.Validation;
using LagoVista.IoT.Web.Common.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JsonConvert = Newtonsoft.Json.JsonConvert;

namespace LagoVista.IoT.Web.Common.Controllers
{
    // Reconciliation is deliberately independent of the date-selected record transfer.
    // null ids means the entire approved scope; an empty array means no identities.
    public interface ICollectionReplicationInventoryProvider
    {
        Task<ReplicationIdentity[]> InventoryAsync(string scope, EntityHeader organization,
            string[] ids, bool source, CancellationToken ct);
    }

    public sealed class ReplicationIdentity
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Key { get; set; }
        public string LastUpdatedDate { get; set; }
        public string Kind { get; set; }
        public string ReviewUrl { get; set; }
        public string DeleteUrl { get; set; }
    }

    public sealed class ReplicationIdentityBatch
    {
        public string Collection { get; set; }
        public string Owner { get; set; }
        public int? Count { get; set; }
        public DateTimeOffset? SourceTimestamp { get; set; }
        public ReplicationIdentity[] Records { get; set; }
    }

    public sealed class ReplicationReconciliationPreview
    {
        public string Collection { get; set; }
        public string ManifestVersion { get; set; }
        public string PreviewToken { get; set; }
        public DateTimeOffset SourceTimestamp { get; set; }
        public int DevRecordCount { get; set; }
        public int LiveRecordCount { get; set; }
        public ReplicationIdentity[] DevOnly { get; set; }
        public ReplicationIdentity[] LiveOnly { get; set; }
        public bool IdentityParity { get; set; }
        public string ScopeNotice { get; set; }
    }

    public sealed class ReplicationRemediationInput
    {
        public string RecordId { get; set; }
        public string ExpectedVersion { get; set; }
        public string PreviewToken { get; set; }
    }

    public static class ReplicationReconciliation
    {
        public static BsonDocument Projection() => new BsonDocument("_id",1)
            .Add("Name",1).Add("Key",1).Add("Definition.Name",1).Add("Definition.Key",1).Add("LastUpdatedDate",1);

        private static string StringField(BsonDocument row, string key) =>
            row.GetValue(key,BsonNull.Value).IsString ? row[key].AsString : null;

        public static ReplicationIdentity Identity(BsonDocument row, string kind = null)
        {
            var definition = row.GetValue("Definition",BsonNull.Value);
            var nested = definition.IsBsonDocument ? definition.AsBsonDocument : new BsonDocument();
            var date = row.GetValue("LastUpdatedDate",BsonNull.Value);
            return new ReplicationIdentity { Id=row["_id"].AsString, Kind=kind,
                Name=StringField(row,"Name") ?? StringField(nested,"Name"),
                Key=StringField(row,"Key") ?? StringField(nested,"Key"),
                LastUpdatedDate=date.IsBsonDateTime ? date.ToUniversalTime().ToString("O") :
                    date.IsString ? date.AsString : null };
        }

        public static BsonDocument Restrict(BsonDocument scope, string[] ids) =>
            ids == null ? scope : DateDrivenReplication.And(scope,DateDrivenReplication.Ids(ids));

        public static async Task<ReplicationIdentity[]> ReadAsync(IMongoDatabase db, ICollectionReplicationProvider provider,
            string collection, EntityHeader organization, string[] ids, bool source, CancellationToken ct)
        {
            if (ids != null && ids.Length == 0) return Array.Empty<ReplicationIdentity>();
            if (provider != null)
            {
                if (provider is not ICollectionReplicationInventoryProvider inventory)
                    throw new InvalidOperationException("This provider does not yet provide a scoped identity inventory.");
                return await inventory.InventoryAsync(collection,organization,ids,source,ct);
            }
            if (CollectionReplicationController.ProviderScope(collection))
                throw new InvalidOperationException("Replication provider unavailable.");
            // A missing physical source collection is unavailable, not evidence that all rows were deleted.
            if (source)
            {
                using var cursor = await db.ListCollectionNamesAsync(new ListCollectionNamesOptions {
                    Filter = new BsonDocument("name",collection) },ct);
                if (!(await cursor.ToListAsync(ct)).Contains(collection,StringComparer.Ordinal))
                    throw new InvalidOperationException("DEV collection unavailable.");
            }
            var filter = Restrict(new BsonDocument("Organization.Id",organization.Id)
                .Add("_id",new BsonDocument("$type","string")),ids);
            var rows = await db.GetCollection<BsonDocument>(collection).Find(filter)
                .Project<BsonDocument>(Projection()).ToListAsync(ct);
            return rows.Select(row=>Identity(row)).ToArray();
        }

        public static bool Valid(ReplicationIdentity[] rows, string[] ids, int? count)
        {
            if (rows == null || !count.HasValue || rows.Length != count ||
                rows.Any(r=>r==null || String.IsNullOrWhiteSpace(r.Id)) ||
                rows.Select(r=>r.Id).Distinct(StringComparer.Ordinal).Count()!=rows.Length) return false;
            if (ids==null) return true;
            var allowed = ids.ToHashSet(StringComparer.Ordinal);
            return rows.All(r=>allowed.Contains(r.Id));
        }

        public static bool MatchBatch(ReplicationIdentityBatch batch, string scope, string owner, string[] ids) =>
            batch!=null && batch.Collection==scope && batch.Owner==owner && batch.SourceTimestamp.HasValue &&
            Valid(batch.Records,ids,batch.Count);

        public static bool Additive(string scope) => EntityBaseReplicationProvider.IsTracked(scope) ||
            scope == ProducedArtifactReplicationProvider.Scope;

        // Native domain URLs are not caller-supplied. Never use an absolute URL, query, fragment
        // or arbitrary endpoint; the trusted type definition supplies a single-record template.
        public static string NativeUrl(string template, string id, bool api)
        {
            if (String.IsNullOrWhiteSpace(template) || String.IsNullOrWhiteSpace(id) ||
                !template.StartsWith(api ? "/api/" : "/",StringComparison.Ordinal) ||
                template.StartsWith("//",StringComparison.Ordinal) ||
                template.Contains("..") || template.Contains('?') || template.Contains('#') ||
                template.Contains('\\') || !template.EndsWith("/{id}",StringComparison.Ordinal) ||
                template.Substring(0,template.Length-4).Contains('{')) return null;
            return template.Substring(0,template.Length-4)+Uri.EscapeDataString(id);
        }

        // These native manager delete paths were reviewed: both authorize ownership, call
        // ConfirmNoDepenenciesAsync, and use the domain repository. Other types remain
        // review/link-only until their deletion semantics are established (VTM cascades sessions).
        public static bool ReviewedDeleteType(string entityType) =>
            entityType=="VirtualTeamDepartment" || entityType=="AgentPersonaDefinition";

        public static ReplicationReconciliationPreview Compare(string scope, string version, DateTimeOffset timestamp,
            ReplicationIdentity[] source, ReplicationIdentity[] destination, string[] ids)
        {
            if (!Valid(source,ids,source?.Length) || !Valid(destination,ids,destination?.Length))
                throw new InvalidOperationException("Incomplete or duplicate scoped identity inventory.");
            var sourceIds = source.Select(x=>x.Id).ToHashSet(StringComparer.Ordinal);
            var destIds = destination.Select(x=>x.Id).ToHashSet(StringComparer.Ordinal);
            var devOnly = source.Where(x=>!destIds.Contains(x.Id)).OrderBy(x=>x.Id,StringComparer.Ordinal).ToArray();
            var liveOnly = destination.Where(x=>!sourceIds.Contains(x.Id)).OrderBy(x=>x.Id,StringComparer.Ordinal).ToArray();
            // Only destination-native routes are exposed, never routes supplied by the DEV peer.
            foreach (var row in devOnly) { row.DeleteUrl=null; row.ReviewUrl=null; }
            if (Additive(scope)) foreach (var row in liveOnly) row.DeleteUrl=null;
            string notice = EntityBaseReplicationProvider.IsTracked(scope)
                ? "Tracked membership only: LIVE is checked for the enrolled DEV IDs; unrelated or formerly tracked media is not a cleanup target."
                : scope==ProducedArtifactReplicationProvider.Scope
                    ? "Sample membership only: LIVE-only samples may be excluded in DEV, not necessarily absent. Review only; no deletion."
                    : ids!=null ? "Only explicit manifest IDs were compared; records outside the selection are not cleanup targets." : null;
            return new ReplicationReconciliationPreview {
                Collection=scope, ManifestVersion=version, SourceTimestamp=timestamp, DevRecordCount=source.Length,
                LiveRecordCount=destination.Length, DevOnly=devOnly, LiveOnly=liveOnly,
                IdentityParity=devOnly.Length==0 && liveOnly.Length==0, ScopeNotice=notice,
                PreviewToken=Token(scope,version,source,destination) };
        }

        public static string Token(string scope, string version, ReplicationIdentity[] source, ReplicationIdentity[] destination)
        {
            BsonArray Rows(ReplicationIdentity[] items) => new BsonArray(items.OrderBy(x=>x.Id,StringComparer.Ordinal)
                .Select(x=>new BsonDocument("id",x.Id).Add("name",x.Name??"").Add("key",x.Key??"")
                    .Add("date",x.LastUpdatedDate??"").Add("kind",x.Kind??"")));
            var state = new BsonDocument("scope",scope).Add("version",version)
                .Add("source",Rows(source)).Add("destination",Rows(destination));
            using var hash=System.Security.Cryptography.SHA256.Create();
            return Convert.ToBase64String(hash.ComputeHash(state.ToBson()));
        }

        public static ReplicationIdentity ConfirmRemoval(ReplicationReconciliationPreview current, ReplicationRemediationInput input)
        {
            if (current==null || input==null || String.IsNullOrWhiteSpace(input.RecordId) ||
                input.ExpectedVersion!=current.ManifestVersion || input.PreviewToken!=current.PreviewToken ||
                Additive(current.Collection)) return null;
            return current.LiveOnly.SingleOrDefault(x=>x.Id==input.RecordId && !String.IsNullOrWhiteSpace(x.DeleteUrl));
        }
    }

    public partial class CollectionReplicationController
    {
        private async Task<(ReplicationReconciliationPreview Preview, ReplicationIdentity[] Source, ReplicationIdentity[] Destination)> ReconcileCoreAsync(
            string collection, CancellationToken ct)
        {
            if (signing==null || !Coordinator || !Local || !Valid(Owner) || !Supported(collection) ||
                !Uri.TryCreate(_config["DefinitionRelease:DevBaseUrl"],UriKind.Absolute,out var root) ||
                root.Scheme!="https" || root.UserInfo.Length!=0) throw new InvalidOperationException("Configured LIVE coordinator and DEV access required.");
            var manifest=await Load(collection,ct);
            if (manifest==null || !manifest.Enabled || manifest.CollectionName!=collection)
                throw new InvalidOperationException("Enabled matching manifest required.");
            var ids=manifest.RecordIds?.Length>0 ? manifest.RecordIds : null;
            var uri=new Uri(root,"/api/collection-replication/identity-inventory/"+Uri.EscapeDataString(collection));
            if (ids!=null) uri=new Uri(uri.AbsoluteUri+"?"+String.Join("&",ids.Select(id=>"recordIds="+Uri.EscapeDataString(id))));
            using var response=await FetchSignedAsync(uri,ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("DEV identity inventory failed: HTTP "+(int)response.StatusCode+". Check both host versions and source scope.");
            var batch=JsonConvert.DeserializeObject<ReplicationIdentityBatch>(await response.Content.ReadAsStringAsync(ct));
            if (!ReplicationReconciliation.MatchBatch(batch,collection,Owner,ids))
                throw new InvalidOperationException("Incomplete or mismatched DEV identity inventory.");
            var localIds=EntityBaseReplicationProvider.IsTracked(collection) ? batch.Records.Select(x=>x.Id).ToArray() : ids;
            var local=await ReplicationReconciliation.ReadAsync(Database(),Provider(collection),collection,Organization(Target),localIds,false,ct);
            // Native managers operate on the active organization, not the replication configuration.
            // Never offer a native DELETE path if those organizations differ.
            if (!String.Equals(OrgEntityHeader?.Id,Target,StringComparison.OrdinalIgnoreCase))
                foreach (var row in local) { row.DeleteUrl=null; row.ReviewUrl=null; }
            var preview=ReplicationReconciliation.Compare(collection,manifest.ETag,batch.SourceTimestamp.Value,batch.Records,local,ids);
            return (preview,batch.Records,local);
        }

        [McpEndpoint("replication-reconcile",FamilyId="replication",
            Description="Read-only LIVE coordinator: compare the full scoped DEV and LIVE ID inventories for an enabled manifest. Reports DEV-only and LIVE-only records independently of the sync watermark. Never deletes or writes records.")]
        [HttpGet("reconcile/{collection}")]
        public async Task<InvokeResult<ReplicationReconciliationPreview>> ReconcileAsync([FromRoute] string collection,CancellationToken ct=default)
        {
            try { return InvokeResult<ReplicationReconciliationPreview>.Create((await ReconcileCoreAsync(collection,ct)).Preview); }
            catch (InvalidOperationException ex) { return InvokeResult<ReplicationReconciliationPreview>.FromError(ex.Message); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return InvokeResult<ReplicationReconciliationPreview>.FromError("Identity reconciliation failed: "+ex.GetType().Name); }
        }

        // The UI explicitly confirms one record, then immediately invokes the existing native
        // domain DELETE route with its current credentials. No general/raw deletion endpoint.
        [HttpPost("review-removal/{collection}")]
        public async Task<InvokeResult<ReplicationIdentity>> ReviewRemovalAsync([FromRoute] string collection,
            [FromBody] ReplicationRemediationInput input,CancellationToken ct=default)
        {
            try
            {
                var current=await ReconcileCoreAsync(collection,ct);
                var row=ReplicationReconciliation.ConfirmRemoval(current.Preview,input);
                if (row==null) return InvokeResult<ReplicationIdentity>.FromError("Reconcile again: record, source, manifest or destination changed, or use the native domain editor.");
                await JournalRemediationAsync(current.Preview,"Remediation reviewed",row.Id,input.PreviewToken,null,ct);
                return InvokeResult<ReplicationIdentity>.Create(row);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return InvokeResult<ReplicationIdentity>.FromError("Removal review failed: "+ex.GetType().Name); }
        }

        // Verify actual state after the domain action, rather than trusting a reported success.
        [HttpPost("verify-remediation/{collection}")]
        public async Task<InvokeResult<ReplicationReconciliationPreview>> VerifyRemediationAsync([FromRoute] string collection,
            [FromBody] ReplicationRemediationInput input,CancellationToken ct=default)
        {
            try
            {
                if (input==null || String.IsNullOrWhiteSpace(input.RecordId) || ReplicationReconciliation.Additive(collection))
                    return InvokeResult<ReplicationReconciliationPreview>.FromError("Individual managed definition required.");
                var current=await ReconcileCoreAsync(collection,ct);
                if (input.ExpectedVersion!=current.Preview.ManifestVersion)
                    return InvokeResult<ReplicationReconciliationPreview>.FromError("Manifest changed. Reconcile again.");
                if (String.IsNullOrWhiteSpace(input.PreviewToken) ||
                    !String.Equals(OrgEntityHeader?.Id,Target,StringComparison.OrdinalIgnoreCase))
                    return InvokeResult<ReplicationReconciliationPreview>.FromError("Operator review required.");
                var review=await Database().GetCollection<BsonDocument>("CollectionReplicationRun")
                    .Find(new BsonDocument("Organization.Id",Target).Add("CollectionName",collection)
                        .Add("Action","Remediation reviewed").Add("RemediationId",input.RecordId)
                        .Add("RemediationToken",input.PreviewToken).Add("OperatorId",UserEntityHeader.Id))
                    .Limit(1).FirstOrDefaultAsync(ct);
                if (review==null) return InvokeResult<ReplicationReconciliationPreview>.FromError("Matching individual removal review required.");
                var exists=current.Source.Any(x=>x.Id==input.RecordId) || current.Destination.Any(x=>x.Id==input.RecordId);
                await JournalRemediationAsync(current.Preview,exists?"Remediation not verified":"Remediation verified",input.RecordId,input.PreviewToken,
                    exists?"Record is still present in DEV or LIVE scope.":null,ct);
                return InvokeResult<ReplicationReconciliationPreview>.Create(current.Preview);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return InvokeResult<ReplicationReconciliationPreview>.FromError("Remediation verification failed: "+ex.GetType().Name); }
        }

        private Task JournalRemediationAsync(ReplicationReconciliationPreview preview,string action,string id,string token,string failure,CancellationToken ct)
        {
            // Use the existing journal schema. Neither this nor reconciliation mutates a manifest.
            var result=new ApplicationDataReplicationResult();
            if (failure==null) result.DestinationOnly.Add(id);
            else result.Failed[id]=failure;
            var journalPreview=new ReplicationPreview { SourceTimestamp=preview.SourceTimestamp, DevRecordCount=preview.DevRecordCount,
                LiveRecordCount=preview.LiveRecordCount,Comparison=result,PotentialConflicts=Array.Empty<string>() };
            return JournalAsync(new CollectionReplicationManifest { CollectionName=preview.Collection,Organization=Organization(Target) },
                journalPreview,action,DateTime.UtcNow,ct,id,token);
        }
    }

    public sealed partial class CollectionReplicationExportController
    {
        [HttpGet("api/collection-replication/identity-inventory/{collection}")]
        public async Task<IActionResult> IdentityInventoryAsync(string collection,[FromServices] IConfiguration config,
            [FromServices] IWebHostEnvironment env,[FromServices] ISignedRequestPublicKeySetStore keys,
            [FromServices] IMongoStorageClientFactory factory,[FromServices] IApplicationDataStorageSettings settings,
            [FromServices] IEnumerable<ICollectionReplicationProvider> providers,CancellationToken ct,
            [FromQuery] string[] recordIds=null)
        {
            var section=config.GetSection("DefinitionRelease");
            var owner=section["DevOrganizationId"];
            if (!(String.Equals(env.EnvironmentName,"DEV",StringComparison.OrdinalIgnoreCase) ||
                String.Equals(env.EnvironmentName,"Development",StringComparison.OrdinalIgnoreCase)) ||
                !String.Equals(section["Mode"],"Exporter",StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(owner,"N",out var id) || id==Guid.Empty ||
                !CollectionReplicationController.Eligible(collection) ||
                !Authorized(keys,section,Request.Headers[SignedRequestHeaders.AppKey].ToString(),
                    Request.Headers[SignedRequestHeaders.SigningKeyId].ToString(),Request.Headers[SignedRequestHeaders.SignatureAlgorithm].ToString()))
                return StatusCode(403);
            try
            {
                var org=EntityHeader.Create(owner,section["DevOrganizationName"]??"Software Logistics");
                var provider=providers?.SingleOrDefault(p=>p.Handles(collection));
                var ids=recordIds?.Length>0 ? recordIds : null;
                var captured=DateTimeOffset.UtcNow;
                var db=factory.GetDatabase(settings.BuildConnectionString(),settings.DatabaseName);
                var rows=await ReplicationReconciliation.ReadAsync(db,provider,collection,org,ids,true,ct);
                if (!ReplicationReconciliation.Valid(rows,ids,rows?.Length)) return StatusCode(409,"Incomplete identity inventory.");
                foreach (var row in rows) { row.ReviewUrl=null; row.DeleteUrl=null; }
                return Ok(new ReplicationIdentityBatch { Collection=collection,Owner=owner,SourceTimestamp=captured,Count=rows.Length,Records=rows });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return StatusCode(409,"Source identity inventory unavailable."); }
        }
    }
}
