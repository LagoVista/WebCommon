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
    [Authorize, SystemAdmin, ApiController]
    [Route("api/sysadmin/collection-replication")]
    public partial class CollectionReplicationController : LagoVistaBaseController
    {
        private readonly ICollectionReplicationManager manager;
        public CollectionReplicationController(ICollectionReplicationManager manager,
            Microsoft.AspNetCore.Identity.UserManager<global::LagoVista.UserAdmin.Models.Users.AppUser> users,
            global::LagoVista.IoT.Logging.Loggers.IAdminLogger logger) : base(users, logger) => this.manager = manager;

        [McpEndpoint("replication-sample-index-prepare", FamilyId="replication",
            Description="Explicit one-time index setup for the local ProducedArtifact sample replication scope. Creates a compound organization, SampleKind and LastUpdatedDate index only. No business-record writes, sync or watermark changes.")]
        [HttpPost("sample-index-prepare")]
        public Task<InvokeResult<string>> PrepareSampleIndexAsync(CancellationToken ct=default) =>
            manager.PrepareSampleIndexAsync(ct);

        [McpEndpoint("replication-tracked-media-inventory", FamilyId="replication", DevOnly=true,
            Description="Read-only DEV inventory of committed objects referenced by tracked MediaResources. Reports counts, exact object sizes and missing source references; no bytes, bucket scans or writes.")]
        [HttpGet("tracked-media-inventory")]
        public Task<InvokeResult<MediaTransferSummary>> TrackedMediaInventoryAsync(CancellationToken ct = default) =>
            manager.TrackedMediaInventoryAsync(ct);

        [McpEndpoint("replication-tracked-media-verify", FamilyId="replication", DevOnly=true,
            Description="Read-only DEV verification of one exact committed object belonging to a tracked MediaResource. Checks stored size, bytes and checksum, and reports diagnostic reason or content-type fallback. No bytes, URLs or writes.")]
        [HttpGet("tracked-media-verify")]
        public Task<InvokeResult<MediaSourceVerificationResult>> VerifyTrackedMediaAsync(string resourceId,string key,CancellationToken ct=default) =>
            manager.VerifyTrackedMediaAsync(resourceId, key, ct);

        [McpEndpoint("replication-collections", FamilyId="replication", Description="Discover eligible DEV ApplicationData collection names for manifest approval. No record data or writes.")]
        [HttpGet("collections")]
        public Task<InvokeResult<string[]>> CollectionsAsync(CancellationToken ct = default) =>
            manager.CollectionsAsync(ct);

        [HttpGet("history/{collection}")]
        public Task<InvokeResult<RegistrySyncHistory>> HistoryAsync([FromRoute] string collection, CancellationToken ct = default) =>
            manager.HistoryAsync(collection, ct);

        [McpEndpoint("replication-manifest-list", FamilyId="replication", Description="List saved local ApplicationData manifests and sync status.")]
        [HttpGet("manifests")]
        public Task<InvokeResult<List<CollectionReplicationManifest>>> ListAsync(CancellationToken ct = default) =>
            manager.ListAsync(ct);

        [McpEndpoint("replication-manifest-save", FamilyId="replication", Description="Create or update one local manifest using a name from replication-collections. Enabling the LIVE manifest approves manual replication. Supply explicit recordIds (empty for all scoped records) and enabled. All fields replicate. Updates require expectedVersion from ETag. ResetLastSyncDate forces full resync. No data replication.")]
        [HttpPost("manifests")]
        public Task<InvokeResult<CollectionReplicationManifest>> SaveAsync([FromBody] ReplicationSettingsInput input, CancellationToken ct = default) =>
            manager.SaveAsync(input, ct);

        [McpEndpoint("replication-source-read", FamilyId="replication", DevOnly=true, Description="Legacy raw export is retired. Use source inventory or signed pull preview; complete record export is server-to-server only.")]
        [HttpGet("source/{collection}")]
        public Task<InvokeResult<string[]>> ReadAsync([FromRoute] string collection, [FromQuery] DateTimeOffset? lastUpdatedDate = null, CancellationToken ct = default) =>
            manager.ReadAsync(collection, lastUpdatedDate, ct);

        [McpEndpoint("replication-source-inventory", FamilyId="replication", DevOnly=true, Description="Full scoped DEV ID and LastUpdatedDate inventory. Never filtered by the sync watermark.")]
        [HttpGet("inventory/{collection}")]
        public Task<InvokeResult<string[]>> InventoryAsync([FromRoute] string collection, CancellationToken ct = default) =>
            manager.InventoryAsync(collection, ct);

        [McpEndpoint("replication-tracked-bootstrap", FamilyId="replication", DevOnly=true,
            Description="Explicit DEV-only tracking index bootstrap or repair for a selected existing EntityBase or product-catalog root scope. Writes tracking records only; returns selected IDs and missing references, never raw business records or media bytes.")]
        [HttpPost("tracked-bootstrap")]
        public Task<InvokeResult<MediaTrackingResult>> BootstrapTrackedAsync([FromBody] TrackedReplicationBootstrapInput input, CancellationToken ct = default) =>
            manager.BootstrapTrackedAsync(input, ct);

        [McpEndpoint("replication-preview", FamilyId="replication", DevOnly=true, Description="Compare enabled manifest to a complete supplied DEV snapshot (destinationJson array of BSON JSON strings with DEV ownership, [] for empty). No writes or watermark changes. Selection is based on LastUpdatedDate.")]
        [HttpPost("preview")]
        public Task<InvokeResult<ReplicationPreview>> PreviewAsync([FromBody] ReplicationPreviewInput input, CancellationToken ct = default) =>
            manager.PreviewAsync(input, ct);

        [McpEndpoint("replication-destination-preview", FamilyId="replication",
            Description="Read-only full collection comparison. Supply complete DEV replication-source-read JSON strings and the scoped source inventory count. Compares with configured local Software Logistics records, returns only IDs. Never use incremental input.")]
        [HttpPost("destination-preview")]
        public Task<InvokeResult<ReplicationPreview>> DestinationPreviewAsync([FromBody] DestinationPreviewInput input, CancellationToken ct = default) =>
            manager.DestinationPreviewAsync(input, ct);

        [McpEndpoint("replication-pull-preview", FamilyId="replication", Description="Coordinator only. Pull DEV records updated since the manifest watermark. Returns IDs only. No writes.")]
        [HttpGet("pull-preview/{collection}")]
        public Task<InvokeResult<ReplicationPreview>> PullAsync([FromRoute] string collection,
            CancellationToken ct = default) =>
            manager.PullAsync(collection, ct);

        [McpEndpoint("replication-manual-sync", FamilyId="replication", Description="Coordinator only. Execute one explicitly confirmed saved manifest using the preview token and manifest version. Writes destination records; requires operator approval.")]
        [HttpPost("sync/{collection}")]
        public Task<InvokeResult<ReplicationPreview>> SyncAsync([FromRoute] string collection, [FromBody] SyncConfirmation confirmation, CancellationToken ct = default) =>
            manager.SyncAsync(collection, confirmation, UserEntityHeader, ct);

        [HttpPost("check/{collection}")]
        public Task<InvokeResult<ReplicationPreview>> CheckAsync([FromRoute] string collection, CancellationToken ct = default) =>
            manager.CheckAsync(collection, UserEntityHeader, ct);

        [McpEndpoint("replication-reconcile",FamilyId="replication",
            Description="Read-only LIVE coordinator: compare the full scoped DEV and LIVE ID inventories for an enabled manifest. Reports DEV-only and LIVE-only records independently of the sync watermark. Never deletes or writes records.")]
        [HttpGet("reconcile/{collection}")]
        public Task<InvokeResult<ReplicationReconciliationPreview>> ReconcileAsync([FromRoute] string collection,CancellationToken ct=default) =>
            manager.ReconcileAsync(collection, OrgEntityHeader, ct);

        [HttpPost("review-removal/{collection}")]
        public Task<InvokeResult<ReplicationIdentity>> ReviewRemovalAsync([FromRoute] string collection,
            [FromBody] ReplicationRemediationInput input,CancellationToken ct=default) =>
            manager.ReviewRemovalAsync(collection, input, UserEntityHeader, OrgEntityHeader, ct);

        [HttpPost("verify-remediation/{collection}")]
        public Task<InvokeResult<ReplicationReconciliationPreview>> VerifyRemediationAsync([FromRoute] string collection,
            [FromBody] ReplicationRemediationInput input,CancellationToken ct=default) =>
            manager.VerifyRemediationAsync(collection, input, UserEntityHeader, OrgEntityHeader, ct);
    }
}
