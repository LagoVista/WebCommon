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
    // Internal signed export descriptor; no bytes or storage credentials enter a preview.
    public sealed class MediaRevisionObject
    {
        public string ResourceId { get; set; }
        public string RevisionId { get; set; }
        public string Role { get; set; }
        public string Key { get; set; }
        public long? ExpectedSize { get; set; }
        public long? ExpectedCharacterCount { get; set; }
        public string ExpectedSha256 { get; set; }
        public string ContentType { get; set; }
        public long? SourceSize { get; set; }
        public string SourceType { get; set; }
        public string Error { get; set; }
    }

    public sealed class MediaRevisionRecord
    {
        public string ResourceId { get; set; }
        public List<MediaRevisionObject> Objects { get; set; } = new List<MediaRevisionObject>();
        public string Error { get; set; }
    }

    public sealed class MediaObjectFingerprint
    {
        public string ResourceId { get; set; }
        public string Key { get; set; }
        public long Size { get; set; }
        public string Sha256 { get; set; }
        public string ContentType { get; set; }
    }

    public sealed class MediaObjectRead
    {
        public MediaObjectFingerprint Fingerprint { get; set; }
        public byte[] Bytes { get; set; }
        public bool StorageContentTypeFallback { get; set; }
    }

    // One explicitly selected DEV object, verified on the server. No object bytes,
    // signed URL, credential or storage-wide enumeration is exposed.
    public sealed class MediaSourceVerificationResult
    {
        public string ResourceId { get; set; }
        public string RevisionId { get; set; }
        public string Key { get; set; }
        public bool Verified { get; set; }
        public long? ExpectedSize { get; set; }
        public long? VerifiedSize { get; set; }
        public string ContentType { get; set; }
        public bool StorageContentTypeFallback { get; set; }
        public string Error { get; set; }
    }

    public sealed class MediaSourceVerificationException : InvalidOperationException
    {
        public string Code { get; }
        public MediaSourceVerificationException(string code,string message) : base(message) { Code=code; }
    }

    public sealed class MediaTransferSummary
    {
        public int SelectedResources { get; set; }
        public int? CommittedVersions { get; set; }
        public int RequiredObjects { get; set; }
        public long KnownBytes { get; set; }
        public int MissingAtSource { get; set; }
        public int MissingAtDestination { get; set; }
        public int ExistingUnverified { get; set; }
        public int Conflicts { get; set; }
        public int Copied { get; set; }
        public int AlreadyIdentical { get; set; }
        public long CopiedBytes { get; set; }
        public Dictionary<string,string> Failed { get; set; } = new Dictionary<string,string>(StringComparer.Ordinal);
    }
    public interface ICollectionReplicationManager
    {
        Task<InvokeResult<string>> PrepareSampleIndexAsync(CancellationToken ct=default);
        Task<InvokeResult<MediaTransferSummary>> TrackedMediaInventoryAsync(CancellationToken ct = default);
        Task<InvokeResult<MediaSourceVerificationResult>> VerifyTrackedMediaAsync(string resourceId,string key,CancellationToken ct=default);
        Task<InvokeResult<string[]>> CollectionsAsync(CancellationToken ct = default);
        Task<InvokeResult<RegistrySyncHistory>> HistoryAsync(string collection, CancellationToken ct = default);
        Task<InvokeResult<List<CollectionReplicationManifest>>> ListAsync(CancellationToken ct = default);
        Task<InvokeResult<CollectionReplicationManifest>> SaveAsync(ReplicationSettingsInput input, CancellationToken ct = default);
        Task<InvokeResult<string[]>> ReadAsync(string collection, DateTimeOffset? lastUpdatedDate = null, CancellationToken ct = default);
        Task<InvokeResult<string[]>> InventoryAsync(string collection, CancellationToken ct = default);
        Task<InvokeResult<MediaTrackingResult>> BootstrapTrackedAsync(TrackedReplicationBootstrapInput input, CancellationToken ct = default);
        Task<InvokeResult<ReplicationPreview>> PreviewAsync(ReplicationPreviewInput input, CancellationToken ct = default);
        Task<InvokeResult<ReplicationPreview>> DestinationPreviewAsync(DestinationPreviewInput input, CancellationToken ct = default);
        Task<InvokeResult<ReplicationPreview>> PullAsync(string collection,
            CancellationToken ct = default);
        Task<InvokeResult<ReplicationPreview>> SyncAsync(string collection, SyncConfirmation confirmation, EntityHeader actor, CancellationToken ct = default);
        Task<InvokeResult<ReplicationPreview>> CheckAsync(string collection, EntityHeader actor, CancellationToken ct = default);
        Task<InvokeResult<ReplicationReconciliationPreview>> ReconcileAsync(string collection,EntityHeader currentOrganization, CancellationToken ct=default);
        Task<InvokeResult<ReplicationIdentity>> ReviewRemovalAsync(string collection,
            ReplicationRemediationInput input,EntityHeader actor, EntityHeader currentOrganization, CancellationToken ct=default);
        Task<InvokeResult<ReplicationReconciliationPreview>> VerifyRemediationAsync(string collection,
            ReplicationRemediationInput input,EntityHeader actor, EntityHeader currentOrganization, CancellationToken ct=default);
        Task<string> RunScheduledAsync(bool reconcile, EntityHeader actor, CancellationToken ct);
    }
    public interface ICollectionReplicationExportManager
    {
        bool IsEligible(string collection);
        Task<ReplicationBatch> ExportAsync(string collection, DateTimeOffset? since, string[] recordIds, CancellationToken ct);
        Task<MediaObjectRead> ReadMediaObjectAsync(string resourceId, string key, string scope, CancellationToken ct);
        Task<ReplicationIdentityBatch> IdentityInventoryAsync(string collection, string[] recordIds, CancellationToken ct);
    }
}