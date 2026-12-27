using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Storage.StorageProviders.File;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.Core.Models;
using MongoDB.Bson;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.IoT.Web.Common.Controllers
{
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

    // Scope is derived solely from committed MediaResource storage references. No bucket/list scan,
    // arbitrary URL access or folder traversal. Storage keys are normalized exactly as MediaServices'
    // existing S3 file provider normalizes them.
    public static class MediaRevisionReplication
    {
        public const string Scope = EntityBaseReplicationProvider.TrackedPrefix + "MediaResource";
        public const string HashHeader = "X-Replication-SHA256";
        public const string ErrorHeader = "X-Replication-Error";
        public static bool KnownSourceError(string code) =>
            code=="source-missing" || code=="source-read-failed" || code=="source-read-size-mismatch" ||
            code=="source-revision-size-mismatch" || code=="source-hash-mismatch" || code=="source-character-count-mismatch" || code=="source-error";

        // Older objects may have non-MIME storage metadata. Keep valid content types,
        // otherwise use the committed resource's MIME type (or binary), not an invalid HTTP header.
        private static string ValidMime(string value) =>
            System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(value,out var parsed) ? parsed.ToString() : null;

        public static string NormalizeContentType(string storageType,string revisionType) =>
            ValidMime(storageType) ?? ValidMime(revisionType) ?? "application/octet-stream";

        public static string Bucket(string organizationId) => ("dtresource-" + organizationId).ToLowerInvariant();
        internal static string BucketFor(string scope, string organizationId) =>
            scope == ProducedArtifactReplicationProvider.Scope ? ProducedArtifactRevisionReplication.Bucket(organizationId) : Bucket(organizationId);

        internal static MediaRevisionRecord SelectFor(string scope, BsonDocument row) =>
            scope == ProducedArtifactReplicationProvider.Scope ? ProducedArtifactRevisionReplication.Select(row) : Select(row);

        private static string Str(BsonDocument doc, string field)
        {
            var value = doc.GetValue(field, BsonNull.Value);
            return value.IsString ? value.AsString : null;
        }

        private static string Header(BsonDocument doc, string field)
        {
            var value = doc.GetValue(field, BsonNull.Value);
            return value.IsBsonDocument ? Str(value.AsBsonDocument, "Id") : value.IsString ? value.AsString : null;
        }

        private static long? Size(BsonDocument doc)
        {
            var value = doc.GetValue("ContentSize", BsonNull.Value);
            return value.IsInt64 || value.IsInt32 ? value.ToInt64() : (long?)null;
        }

        private static bool Flag(BsonDocument doc, string field) => doc.GetValue(field, BsonNull.Value) == BsonBoolean.True;
        private static bool Same(string a, string b) => String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        private static bool Video(string mime) => mime?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;
        // MongoDB serializes the nested MediaResourceRevision.Id as _id.
        private static string RevisionId(BsonDocument revision) => Str(revision,"_id") ?? Str(revision,"Id");
        private static bool Uncommitted(BsonDocument revision, string pending) =>
            (!String.IsNullOrWhiteSpace(pending) && RevisionId(revision) == pending) ||
            Same(Header(revision,"Status"),"pending") || Same(Header(revision,"Status"),"failed");
        private static string Key(string value) => String.IsNullOrWhiteSpace(value) ? null : value.TrimStart('/');

        public static MediaRevisionRecord Select(BsonDocument envelope)
        {
            var result = new MediaRevisionRecord { ResourceId = envelope["_id"].AsString };
            try
            {
                var doc = envelope["Payload"].AsBsonDocument;
                var kind = Header(doc, "ResourceType");
                var mime = Str(doc, "MimeType");
                if (Flag(doc,"IsFolder") || Same(kind,"folder") || Video(mime) || Same(kind,"video") || Same(kind,"rawvideo"))
                    return result;

                var pending = Str(doc,"PendingRevision");
                var current = Str(doc,"CurrentRevision");
                var historyValue = doc.GetValue("History",BsonNull.Value);
                var history = historyValue.IsBsonArray ? historyValue.AsBsonArray.Where(x=>x.IsBsonDocument)
                    .Select(x=>x.AsBsonDocument).ToArray() : Array.Empty<BsonDocument>();
                var committed = history.Where(x=>!Uncommitted(x,pending) && !Video(Str(x,"MimeType"))).ToArray();
                var currentRow = String.IsNullOrWhiteSpace(current) ? committed.FirstOrDefault() : committed.FirstOrDefault(x=>RevisionId(x)==current);
                if (!String.IsNullOrWhiteSpace(current) && currentRow == null)
                    throw new InvalidOperationException("Current revision is absent or not committed.");

                var objects = new Dictionary<string,MediaRevisionObject>(StringComparer.Ordinal);
                void Add(string key, string revision, string role, long? size, string hash, string contentType)
                {
                    if (String.IsNullOrWhiteSpace(key)) return;
                    var item = new MediaRevisionObject {
                        ResourceId=result.ResourceId, RevisionId=revision ?? "legacy", Role=role, Key=key,
                        ExpectedSize=size, ExpectedSha256=String.IsNullOrWhiteSpace(hash) ? null : hash,
                        ContentType=contentType
                    };
                    if (objects.TryGetValue(key,out var prior))
                    {
                        if ((prior.ExpectedSize.HasValue && item.ExpectedSize.HasValue && prior.ExpectedSize!=item.ExpectedSize) ||
                            (prior.ExpectedSha256!=null && item.ExpectedSha256!=null && !Same(prior.ExpectedSha256,item.ExpectedSha256)))
                            throw new InvalidOperationException("Conflicting immutable revision metadata for key " + key + ".");
                        prior.ExpectedSize ??= item.ExpectedSize;
                        prior.ExpectedSha256 ??= item.ExpectedSha256;
                        return;
                    }
                    objects.Add(key,item);
                }

                var ignored = history.Except(committed).SelectMany(x=>new[]{
                    Key(Str(x,"StorageReferenceName")),Key(Str(x,"ThumbnailStorageReferenceName"))}).Where(x=>x!=null).ToHashSet(StringComparer.Ordinal);
                var rootKey = Key(Str(doc,"StorageReferenceName"));
                var rootThumb = Key(Str(doc,"ThumbnailStorageReferenceName"));
                var rootIsCurrent = currentRow == null || String.IsNullOrWhiteSpace(Str(currentRow,"StorageReferenceName"));
                foreach (var revision in committed)
                {
                    var rev = RevisionId(revision);
                    var key = Key(Str(revision,"StorageReferenceName"));
                    var thumbnail = Key(Str(revision,"ThumbnailStorageReferenceName"));
                    // A committed revision explicitly describing bytes must have its own key,
                    // or be the current legacy revision backed by the root key. Never silently
                    // drop a broken retained revision from an otherwise complete document.
                    if (String.IsNullOrWhiteSpace(key) &&
                        (Size(revision).GetValueOrDefault()>0 || !String.IsNullOrWhiteSpace(Str(revision,"ContentSha256"))) &&
                        !(ReferenceEquals(revision,currentRow) && !String.IsNullOrWhiteSpace(rootKey) && !ignored.Contains(rootKey)))
                        throw new InvalidOperationException("Committed revision " + rev + " has no storage reference.");
                    Add(key,rev,"content",Size(revision),Str(revision,"ContentSha256"),Str(revision,"MimeType") ?? mime);
                    Add(thumbnail,rev,"thumbnail",null,null,null);
                }

                // Root aliases often repeat the current revision. Historical content uses its own
                // fingerprint; prefer a current legacy revision's hash to potentially stale root metadata.
                if (rootKey != null && !ignored.Contains(rootKey) && !objects.ContainsKey(rootKey))
                    Add(rootKey,rootIsCurrent ? current : "legacy","content",
                        rootIsCurrent ? (currentRow==null ? Size(doc) : Size(currentRow) ?? Size(doc)) : null,
                        rootIsCurrent ? (currentRow==null ? Str(doc,"ContentSha256") : Str(currentRow,"ContentSha256") ?? Str(doc,"ContentSha256")) : null,mime);
                if (rootThumb != null && !ignored.Contains(rootThumb) && !objects.ContainsKey(rootThumb))
                    Add(rootThumb,current,"thumbnail",null,null,null);

                if ((Flag(doc,"IsFileUpload") || currentRow != null) && !objects.Values.Any(x=>x.Role=="content") &&
                    String.IsNullOrWhiteSpace(Str(doc,"ExternalUrl")))
                    throw new InvalidOperationException("Committed content has no storage reference.");
                result.Objects = objects.Values.OrderBy(x=>x.Key,StringComparer.Ordinal).ToList();
            }
            catch (InvalidOperationException ex) { result.Error = ex.Message; }
            return result;
        }

        public static MediaRevisionObject Resolve(BsonDocument envelope, string key)
        {
            var record = Select(envelope);
            return record.Error == null ? record.Objects.SingleOrDefault(x=>x.Key==key) : null;
        }

        public static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        public static bool Matches(MediaRevisionObject item, MediaObjectFingerprint fingerprint) =>
            fingerprint != null && fingerprint.ResourceId==item.ResourceId && fingerprint.Key==item.Key &&
            !String.IsNullOrWhiteSpace(fingerprint.Sha256) &&
            (!item.ExpectedSize.HasValue || item.ExpectedSize.Value==fingerprint.Size) &&
            (!item.SourceSize.HasValue || item.SourceSize.Value==fingerprint.Size) &&
            (String.IsNullOrWhiteSpace(item.ExpectedSha256) || Same(item.ExpectedSha256,fingerprint.Sha256));

        // Source export and preview use exact stat calls only. Deduplicate shared keys for this delta.
        public static async Task<MediaRevisionRecord[]> DescribeAsync(IReadOnlyList<BsonDocument> rows, string org,
            IS3AdminRepo storage, CancellationToken ct, string scope = Scope)
        {
            var records = rows.Select(row => SelectFor(scope, row)).ToArray();
            var stats = new Dictionary<string,S3AdminObjectInfo>(StringComparer.Ordinal);
            var failures = new Dictionary<string,string>(StringComparer.Ordinal);
            foreach (var item in records.SelectMany(x=>x.Objects))
            {
                ct.ThrowIfCancellationRequested();
                if (!stats.ContainsKey(item.Key) && !failures.ContainsKey(item.Key))
                {
                    try { stats[item.Key] = await storage.GetObjectOrNullAsync(BucketFor(scope,org),item.Key,ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) { failures[item.Key] = "Source stat failed: " + ex.GetType().Name; }
                }
                if (failures.TryGetValue(item.Key,out var error)) { item.Error=error; continue; }
                var stat=stats[item.Key];
                if (stat==null) { item.Error="Source object missing."; continue; }
                item.SourceSize=stat.SizeBytes;
                item.SourceType=NormalizeContentType(stat.ContentType,item.ContentType);
                if (item.ExpectedSize.HasValue && item.ExpectedSize!=item.SourceSize)
                    item.Error="Source size differs from revision metadata.";
            }
            return records;
        }

        public static bool MatchesSelection(IReadOnlyList<BsonDocument> rows, MediaRevisionRecord[] records, string scope = Scope)
        {
            if (records==null || records.Length!=rows.Count ||
                records.Any(x=>x==null || x.Objects==null || String.IsNullOrWhiteSpace(x.ResourceId)) ||
                records.Select(x=>x.ResourceId).Distinct(StringComparer.Ordinal).Count()!=records.Length) return false;
            var byId=records.ToDictionary(x=>x.ResourceId,StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var expected=SelectFor(scope,row);
                if (!byId.TryGetValue(expected.ResourceId,out var record) || expected.Error!=record.Error ||
                    record.Objects.Count!=expected.Objects.Count || record.Objects.Any(x=>x==null || x.ResourceId!=record.ResourceId)) return false;
                foreach (var obj in expected.Objects)
                {
                    if (record.Objects.Count(x=>x.Key==obj.Key && x.RevisionId==obj.RevisionId && x.Role==obj.Role &&
                        x.ExpectedSize==obj.ExpectedSize && x.ExpectedCharacterCount==obj.ExpectedCharacterCount && x.ExpectedSha256==obj.ExpectedSha256)==0) return false;
                }
            }
            return true;
        }

        public static async Task<MediaObjectRead> ReadSourceAsync(MediaRevisionObject item, string org,
            IS3AdminRepo stats, ICloudFileStorageClient files, CancellationToken ct, string scope = Scope)
        {
            ct.ThrowIfCancellationRequested();
            var bucket = BucketFor(scope,org);
            var stat=await stats.GetObjectOrNullAsync(bucket,item.Key,ct);
            if (stat==null) throw new MediaSourceVerificationException("source-missing","Source object missing.");
            var content=await files.ReadExistingFileAsync(bucket,item.Key);
            ct.ThrowIfCancellationRequested();
            if (content==null || !content.Successful || content.Result==null)
                throw new MediaSourceVerificationException("source-read-failed","Source object could not be read.");
            var bytes=content.Result;
            if (stat.SizeBytes!=bytes.LongLength)
                throw new MediaSourceVerificationException("source-read-size-mismatch",
                    $"Source read length {bytes.LongLength} differs from storage HEAD size {stat.SizeBytes}.");
            if ((item.ExpectedSize.HasValue && item.ExpectedSize.Value!=bytes.LongLength) ||
                (item.SourceSize.HasValue && item.SourceSize.Value!=bytes.LongLength))
                throw new MediaSourceVerificationException("source-revision-size-mismatch",
                    $"Source read length {bytes.LongLength} differs from revision or preview size.");
            if (item.ExpectedCharacterCount.HasValue && System.Text.Encoding.UTF8.GetString(bytes).Length != item.ExpectedCharacterCount.Value)
                throw new MediaSourceVerificationException("source-character-count-mismatch","Human content character count differs from committed artifact metadata.");
            var fingerprint=new MediaObjectFingerprint { ResourceId=item.ResourceId,Key=item.Key,Size=bytes.LongLength,
                Sha256=Digest(bytes),ContentType=NormalizeContentType(stat.ContentType,item.ContentType) };
            if (!Matches(item,fingerprint))
                throw new MediaSourceVerificationException("source-hash-mismatch","Source object SHA-256 differs from revision metadata.");
            return new MediaObjectRead { Fingerprint=fingerprint, Bytes=bytes, StorageContentTypeFallback=ValidMime(stat.ContentType)==null };
        }

        internal static string Failure(MediaRevisionObject item,string reason) =>
            "Revision " + item.RevisionId + " (" + item.Role + "), key " + item.Key + ": " + reason;

        public static MediaTransferSummary SourceSummary(MediaRevisionRecord[] records)
        {
            var objects=records.SelectMany(x=>x.Objects).GroupBy(x=>x.Key,StringComparer.Ordinal).ToArray();
            var summary=new MediaTransferSummary { SelectedResources=records.Length, RequiredObjects=objects.Length,
                KnownBytes=objects.Sum(g=>g.FirstOrDefault(x=>x.SourceSize.HasValue)?.SourceSize ?? 0),
                MissingAtSource=objects.Count(g=>g.Any(x=>x.Error=="Source object missing.")) };
            foreach (var record in records)
            {
                if (record.Error!=null) summary.Failed[record.ResourceId]=record.Error;
                else if (record.Objects.FirstOrDefault(x=>x.Error!=null || !x.SourceSize.HasValue) is MediaRevisionObject item)
                    summary.Failed[record.ResourceId]=Failure(item,item.Error ?? "Source object size unavailable.");
            }
            return summary;
        }

        public static async Task<MediaTransferPlan> PreviewAsync(MediaRevisionRecord[] records, string target,
            IS3AdminRepo storage, CancellationToken ct, string scope = Scope)
        {
            var plan=new MediaTransferPlan(records,target,scope);
            var summary=plan.Summary;
            var objects=records.SelectMany(r=>r.Objects).GroupBy(x=>x.Key,StringComparer.Ordinal).ToArray();
            summary.RequiredObjects=objects.Length;
            if (scope == ProducedArtifactReplicationProvider.Scope)
                summary.CommittedVersions=records.SelectMany(r=>r.Objects).Select(x=>(x.ResourceId,x.RevisionId)).Distinct().Count();
            summary.KnownBytes=objects.Sum(g=>g.FirstOrDefault(x=>x.SourceSize.HasValue)?.SourceSize ?? 0);
            foreach (var record in records)
                if (record.Error!=null) summary.Failed[record.ResourceId]=record.Error;
            foreach (var group in objects)
            {
                ct.ThrowIfCancellationRequested();
                var first=group.First();
                if (group.Any(x=>x.Error!=null || !x.SourceSize.HasValue))
                {
                    if (group.Any(x=>x.Error=="Source object missing.")) summary.MissingAtSource++;
                    foreach (var item in group.Where(x=>x.Error!=null || !x.SourceSize.HasValue))
                        summary.Failed[item.ResourceId]=Failure(item,item.Error ?? "Source object size unavailable.");
                }
                var valid=group.Where(x=>!summary.Failed.ContainsKey(x.ResourceId)).ToArray();
                if (valid.Length==0) continue;
                try
                {
                    var stat=await storage.GetObjectOrNullAsync(BucketFor(scope,target),first.Key,ct);
                    plan.TargetObjects[first.Key]=stat;
                    if (stat==null) summary.MissingAtDestination++;
                    else if (valid.Any(x=>x.SourceSize!=stat.SizeBytes))
                    {
                        summary.Conflicts++;
                        foreach (var item in valid.Where(x=>x.SourceSize!=stat.SizeBytes))
                            summary.Failed[item.ResourceId]=Failure(item,"Destination key exists with a different size.");
                    }
                    else summary.ExistingUnverified++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    foreach (var item in valid)
                        summary.Failed[item.ResourceId]=Failure(item,"Destination stat failed: " + ex.GetType().Name);
                }
            }
            return plan;
        }
    }

    internal sealed class ImmutableMediaConflictException : InvalidOperationException
    {
        public ImmutableMediaConflictException(string message) : base(message) { }
    }

    public sealed class MediaTransferPlan
    {
        private readonly MediaRevisionRecord[] _records;
        private readonly string _target;
        private readonly string _scope;
        internal Dictionary<string,S3AdminObjectInfo> TargetObjects { get; } = new Dictionary<string,S3AdminObjectInfo>(StringComparer.Ordinal);
        public MediaTransferSummary Summary { get; }

        internal MediaTransferPlan(MediaRevisionRecord[] records,string target,string scope=MediaRevisionReplication.Scope)
        {
            _records=records;
            _target=target;
            _scope=scope;
            Summary=new MediaTransferSummary { SelectedResources=records.Length };
        }

        // Only confirmed sync invokes this method. Each object is copied/read/verified independently.
        // A successful copy remains for retry; no delete or overwrite of immutable keys.
        public async Task TransferAsync(ICloudFileStorageClient files,
            Func<MediaRevisionObject,bool,CancellationToken,Task<MediaObjectRead>> fetch,
            CancellationToken ct)
        {
            var verified=new Dictionary<string,MediaObjectFingerprint>(StringComparer.Ordinal);
            var conflicts=new HashSet<string>(StringComparer.Ordinal);
            var bucket=MediaRevisionReplication.BucketFor(_scope,_target);
            foreach (var record in _records)
            {
                if (Summary.Failed.ContainsKey(record.ResourceId)) continue;
                foreach (var item in record.Objects)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (verified.TryGetValue(item.Key,out var prior))
                        {
                            // Same key may be referenced by multiple resources; verify against each
                            // source descriptor and fetch fingerprint only when no persisted hash exists.
                            var expected=item.ExpectedSha256==null ? (await fetch(item,false,ct)).Fingerprint :
                                new MediaObjectFingerprint { ResourceId=item.ResourceId,Key=item.Key,Size=item.SourceSize.Value,Sha256=item.ExpectedSha256 };
                            if (!MediaRevisionReplication.Matches(item,expected) || prior.Size!=expected.Size ||
                                !String.Equals(prior.Sha256,expected.Sha256,StringComparison.OrdinalIgnoreCase))
                                throw new ImmutableMediaConflictException("Shared immutable key conflicts with verified content.");
                            continue;
                        }
                        if (!TargetObjects.TryGetValue(item.Key,out var target))
                            throw new InvalidOperationException("Destination state unavailable.");
                        if (target!=null)
                        {
                            var expected=item.ExpectedSha256==null ? (await fetch(item,false,ct)).Fingerprint :
                                new MediaObjectFingerprint { ResourceId=item.ResourceId,Key=item.Key,Size=item.SourceSize.Value,Sha256=item.ExpectedSha256 };
                            if (!MediaRevisionReplication.Matches(item,expected))
                                throw new InvalidOperationException("Source fingerprint differs from revision metadata.");
                            await VerifyDestinationAsync(files,bucket,item,expected,ct);
                            verified[item.Key]=expected;
                            Summary.AlreadyIdentical++;
                            continue;
                        }

                        var incoming=await fetch(item,true,ct);
                        var fingerprint=incoming?.Fingerprint;
                        if (!MediaRevisionReplication.Matches(item,fingerprint) || incoming.Bytes==null ||
                            incoming.Bytes.LongLength!=fingerprint.Size ||
                            !String.Equals(MediaRevisionReplication.Digest(incoming.Bytes),fingerprint.Sha256,StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Received content failed size or SHA-256 verification.");

                        var uploaded=await files.AddFileAsync(bucket,item.Key,incoming.Bytes,
                            MediaRevisionReplication.NormalizeContentType(item.SourceType,fingerprint.ContentType ?? item.ContentType),rejectUpdates:true);
                        // A conditional create can lose a race. Read the exact destination key and
                        // accept only identical bytes, even if the write returned an error.
                        await VerifyDestinationAsync(files,bucket,item,fingerprint,ct);
                        verified[item.Key]=fingerprint;
                        if (uploaded?.Successful==true)
                        {
                            Summary.Copied++;
                            Summary.CopiedBytes+=fingerprint.Size;
                        }
                        else Summary.AlreadyIdentical++;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        // Avoid leaking provider exceptions containing URLs or sensitive request data.
                        if (ex is ImmutableMediaConflictException && conflicts.Add(item.Key)) Summary.Conflicts++;
                        Summary.Failed[record.ResourceId]=MediaRevisionReplication.Failure(item,
                            ex is InvalidOperationException ? ex.Message : "Transfer failed: " + ex.GetType().Name);
                        break;
                    }
                }
            }
        }

        public async Task<ApplicationDataReplicationResult> ApplyAsync(ICloudFileStorageClient files,
            Func<MediaRevisionObject,bool,CancellationToken,Task<MediaObjectRead>> fetch,
            ICollectionReplicationProvider provider, EntityHeader organization, EntityHeader user,
            IReadOnlyList<BsonDocument> source, IReadOnlyList<BsonDocument> destination, CancellationToken ct)
        {
            await TransferAsync(files,fetch,ct);
            var ready=source.Where(x=>!Summary.Failed.ContainsKey(x["_id"].AsString)).ToArray();
            var ids=ready.Select(x=>x["_id"].AsString).ToHashSet(StringComparer.Ordinal);
            var local=destination.Where(x=>ids.Contains(x["_id"].AsString)).ToArray();
            var result=ready.Length==0 ? new ApplicationDataReplicationResult() :
                await provider.ApplyAsync(_scope,organization,user,ready,local,
                    DateDrivenReplication.Plan(_scope,ready,local),ct);
            foreach (var failure in Summary.Failed) result.Failed[failure.Key]=failure.Value;
            return result;
        }

        private static async Task VerifyDestinationAsync(ICloudFileStorageClient files,string bucket,
            MediaRevisionObject item,MediaObjectFingerprint expected,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var existing=await files.ReadExistingFileAsync(bucket,item.Key);
            if (existing==null || !existing.Successful || existing.Result==null)
                throw new InvalidOperationException("Destination object could not be verified.");
            if (existing.Result.LongLength!=expected.Size ||
                !String.Equals(MediaRevisionReplication.Digest(existing.Result),expected.Sha256,StringComparison.OrdinalIgnoreCase))
                throw new ImmutableMediaConflictException("Destination immutable key contains different content.");
        }
    }
}
