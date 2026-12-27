using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Storage.StorageProviders.File;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.Core.Models;
using LagoVista.Core.Validation;
using LagoVista.IoT.Web.Common.Attributes;
using LagoVista.IoT.Web.Common.Controllers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MongoDB.Bson;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.IoT.Web.Common.Tests
{
    [TestClass]
    public class MediaRevisionReplicationTests
    {
        private const string Source = "C8AD4589F26842E7A1AEFBAEFC979C9B";
        private const string Target = "AA2C78499D0140A5A9CE4B7581EF9691";
        private static readonly byte[] Bytes = new byte[] { 1, 2, 3 };
        private static string Hash => MediaRevisionReplication.Digest(Bytes);
        private static BsonDocument Row(string id, BsonDocument payload) => new BsonDocument("_id",id)
            .Add("Payload",payload).Add("Organization",new BsonDocument("Id",Source)).Add("EntityType","MediaResource")
            .Add("LastUpdatedDate",new BsonDateTime(DateTime.UtcNow));
        private static BsonDocument Revision(string id,string key,string status="ready",string thumbnail=null) =>
            new BsonDocument("_id",id).Add("StorageReferenceName",key).Add("Status",new BsonDocument("Id",status))
                .Add("ContentSize",Bytes.Length).Add("ContentSha256",Hash).Add("MimeType","image/png")
                .Add("ThumbnailStorageReferenceName",thumbnail==null ? (BsonValue)BsonNull.Value : new BsonString(thumbnail));
        private static BsonDocument Legacy(string id,string key,bool withHash=true) => Row(id,
            new BsonDocument("StorageReferenceName",key).Add("MimeType","image/png")
                .Add("ContentSize",Bytes.Length).Add("ContentSha256",withHash ? (BsonValue)new BsonString(Hash) : BsonNull.Value));
        private static S3AdminObjectInfo Stat(string key,long size=3) => new S3AdminObjectInfo {Key=key,SizeBytes=size,ContentType="image/png"};

        [TestMethod]
        public void SelectsOnlyCommittedHistoryAndActualAliases()
        {
            var row=Row("media",new BsonDocument("CurrentRevision","current").Add("PendingRevision","pending")
                .Add("ResourceType",new BsonDocument("Id","picture"))
                .Add("StorageReferenceName","new.png").Add("ContentSha256","stale-root-hash")
                .Add("ThumbnailStorageReferenceName","current-thumb.webp")
                .Add("History",new BsonArray { Revision("current","new.png",thumbnail:"current-thumb.webp"),
                    Revision("old","old.png",thumbnail:"old-thumb.webp"),
                    Revision("pending","pending.png",thumbnail:"pending-thumb.webp"), Revision("failed","failed.png","failed") }));
            var record=MediaRevisionReplication.Select(row);
            Assert.IsNull(record.Error);
            CollectionAssert.AreEquivalent(new[]{"new.png","old.png","current-thumb.webp","old-thumb.webp"},record.Objects.Select(x=>x.Key).ToArray());
            Assert.AreEqual(Hash,record.Objects.Single(x=>x.Key=="new.png").ExpectedSha256);
            Assert.IsNull(record.Objects.Single(x=>x.Key=="current-thumb.webp").ExpectedSha256);
            Assert.IsNull(MediaRevisionReplication.Resolve(row,"pending.png"));
            Assert.IsNull(MediaRevisionReplication.Resolve(row,"unrelated.png"));
            Assert.AreEqual("old",MediaRevisionReplication.Resolve(row,"old.png").RevisionId);
        }

        [TestMethod]
        public void PersistedMongoRevisionWithNullStatusResolvesCurrentAndPendingIds()
        {
            var current=Revision("current","current.media");
            current["Status"]=BsonNull.Value;
            var pending=Revision("pending","pending.media");
            pending["Status"]=BsonNull.Value;
            var row=Row("media",new BsonDocument("CurrentRevision","current").Add("PendingRevision","pending")
                .Add("IsFileUpload",true).Add("StorageReferenceName","current.media")
                .Add("ContentSize",Bytes.Length).Add("ContentSha256",Hash)
                .Add("ResourceType",new BsonDocument("Id","picture"))
                .Add("History",new BsonArray { current, pending }));
            var record=MediaRevisionReplication.Select(row);
            Assert.IsNull(record.Error);
            Assert.AreEqual(1,record.Objects.Count);
            Assert.AreEqual("current",record.Objects.Single().RevisionId);
            Assert.AreEqual("current.media",record.Objects.Single().Key);
            Assert.IsNull(MediaRevisionReplication.Resolve(row,"pending.media"));
        }

        [TestMethod]
        public void LegacyLinkFolderVideoAndMissingCurrent()
        {
            var legacy=Legacy("legacy","/legacy.png");
            Assert.AreEqual("legacy.png",MediaRevisionReplication.Select(legacy).Objects.Single().Key);
            Assert.AreEqual(Hash,MediaRevisionReplication.Select(legacy).Objects.Single().ExpectedSha256);
            Assert.AreEqual(0,MediaRevisionReplication.Select(Row("link",new BsonDocument("ExternalUrl","https://example.com/image.png"))).Objects.Count);
            Assert.AreEqual(0,MediaRevisionReplication.Select(Row("folder",new BsonDocument("ResourceType",new BsonDocument("Id","folder")))).Objects.Count);
            Assert.AreEqual(0,MediaRevisionReplication.Select(Row("video",new BsonDocument("MimeType","video/mp4")
                .Add("StorageReferenceName","video.mp4"))).Objects.Count);
            Assert.IsNotNull(MediaRevisionReplication.Select(Row("broken",new BsonDocument("CurrentRevision","not-present"))).Error);
            Assert.IsTrue(Attribute.IsDefined(typeof(CollectionReplicationExportController),typeof(RequireSignedRequestAttribute)));
        }

        [TestMethod]
        public async Task SourceInventoryDeduplicatesExactKeysAndDetectsMissing()
        {
            var stats=new Mock<IS3AdminRepo>(MockBehavior.Strict);
            stats.Setup(x=>x.GetObjectOrNullAsync(MediaRevisionReplication.Bucket(Source),"same",It.IsAny<CancellationToken>()))
                .ReturnsAsync(Stat("same"));
            stats.Setup(x=>x.GetObjectOrNullAsync(MediaRevisionReplication.Bucket(Source),"absent",It.IsAny<CancellationToken>()))
                .ReturnsAsync((S3AdminObjectInfo)null);
            var rows=new[]{Legacy("one","same"),Legacy("two","same"),Legacy("three","absent")};
            var report=await MediaRevisionReplication.DescribeAsync(rows,Source,stats.Object,default);
            Assert.IsTrue(MediaRevisionReplication.MatchesSelection(rows,report));
            Assert.IsFalse(MediaRevisionReplication.MatchesSelection(rows,report.Take(2).ToArray()));
            var summary=MediaRevisionReplication.SourceSummary(report);
            Assert.AreEqual(2,summary.RequiredObjects);
            Assert.AreEqual(3L,summary.KnownBytes);
            Assert.AreEqual(1,summary.MissingAtSource);
            Assert.IsTrue(summary.Failed.ContainsKey("three"));
            stats.Verify(x=>x.GetObjectOrNullAsync(MediaRevisionReplication.Bucket(Source),"same",It.IsAny<CancellationToken>()),Times.Once);
            stats.Verify(x=>x.GetObjectOrNullAsync(MediaRevisionReplication.Bucket(Source),"absent",It.IsAny<CancellationToken>()),Times.Once);
            stats.VerifyNoOtherCalls();
            report[0].Objects[0].Key="unrelated";
            Assert.IsFalse(MediaRevisionReplication.MatchesSelection(rows,report));
        }

        private static MediaRevisionRecord Described(BsonDocument row)
        {
            var r=MediaRevisionReplication.Select(row);
            foreach (var item in r.Objects) { item.SourceSize=Bytes.Length; item.SourceType="image/png"; }
            return r;
        }

        private static MediaObjectRead Download(MediaRevisionObject item,bool bytes) =>
            new MediaObjectRead { Bytes=bytes ? Bytes : null,Fingerprint=new MediaObjectFingerprint {
                ResourceId=item.ResourceId,Key=item.Key,Size=Bytes.Length,Sha256=Hash,ContentType="image/png" }};

        [TestMethod]
        public async Task CopyOnlyMissingThenVerifyAndApplyMetadata()
        {
            var row=Legacy("copy","new");
            var stats=new Mock<IS3AdminRepo>(MockBehavior.Strict);
            var bucket=MediaRevisionReplication.Bucket(Target);
            stats.Setup(x=>x.GetObjectOrNullAsync(bucket,"new",It.IsAny<CancellationToken>())).ReturnsAsync((S3AdminObjectInfo)null);
            var plan=await MediaRevisionReplication.PreviewAsync(new[]{Described(row)},Target,stats.Object,default);
            Assert.AreEqual(1,plan.Summary.MissingAtDestination);
            var files=new Mock<ICloudFileStorageClient>(MockBehavior.Strict);
            var calls=new List<string>();
            files.Setup(x=>x.AddFileAsync(bucket,"new",It.IsAny<byte[]>(),"image/png",null,true))
                .Callback(()=>calls.Add("write")).ReturnsAsync(InvokeResult<Uri>.Create(new Uri("https://example.com/stored")));
            files.Setup(x=>x.ReadExistingFileAsync(bucket,"new")).Callback(()=>calls.Add("verify"))
                .ReturnsAsync(InvokeResult<byte[]>.Create(Bytes));
            var provider=new Mock<ICollectionReplicationProvider>(MockBehavior.Strict);
            provider.Setup(x=>x.ApplyAsync(MediaRevisionReplication.Scope,It.IsAny<EntityHeader>(),It.IsAny<EntityHeader>(),
                It.IsAny<IReadOnlyList<BsonDocument>>(),It.IsAny<IReadOnlyList<BsonDocument>>(),It.IsAny<ApplicationDataReplicationResult>(),It.IsAny<CancellationToken>()))
                .Callback(()=>calls.Add("apply")).ReturnsAsync(new ApplicationDataReplicationResult());
            var result=await plan.ApplyAsync(files.Object,(item,bytes,ct)=>{
                Assert.IsTrue(bytes); calls.Add("fetch"); return Task.FromResult(Download(item,bytes));
            },provider.Object,EntityHeader.Create(Target,"target"),EntityHeader.Create("user","user"),new[]{row},Array.Empty<BsonDocument>(),default);
            CollectionAssert.AreEqual(new[]{"fetch","write","verify","apply"},calls);
            Assert.AreEqual(1,plan.Summary.Copied);
            Assert.AreEqual(3L,plan.Summary.CopiedBytes);
            Assert.AreEqual(0,result.Failed.Count);
        }

        [TestMethod]
        public async Task ExistingIdenticalUsesFingerprintOnlyForLegacyAndNeverUploads()
        {
            var stats=new Mock<IS3AdminRepo>(MockBehavior.Strict);
            var bucket=MediaRevisionReplication.Bucket(Target);
            stats.Setup(x=>x.GetObjectOrNullAsync(bucket,It.IsAny<string>(),It.IsAny<CancellationToken>()))
                .ReturnsAsync(Stat("existing"));
            var plan=await MediaRevisionReplication.PreviewAsync(new[]{Described(Legacy("one","hashed")),Described(Legacy("two","legacy",false))},
                Target,stats.Object,default);
            Assert.AreEqual(2,plan.Summary.ExistingUnverified);
            var files=new Mock<ICloudFileStorageClient>(MockBehavior.Strict);
            files.Setup(x=>x.ReadExistingFileAsync(bucket,It.IsAny<string>())).ReturnsAsync(InvokeResult<byte[]>.Create(Bytes));
            var requests=new List<string>();
            await plan.TransferAsync(files.Object,(item,bytes,ct)=>{
                Assert.IsFalse(bytes); requests.Add(item.Key); return Task.FromResult(Download(item,bytes));
            },default);
            CollectionAssert.AreEqual(new[]{"legacy"},requests);
            Assert.AreEqual(2,plan.Summary.AlreadyIdentical);
            Assert.AreEqual(0,plan.Summary.Copied);
            Assert.AreEqual(0,plan.Summary.Failed.Count);
        }

        [TestMethod]
        public async Task SameSizeConflictBlocksAffectedMetadataAndLeavesGoodRecordEligible()
        {
            var rows=new[]{Legacy("bad","collision"),Legacy("good","identical")};
            var stats=new Mock<IS3AdminRepo>(MockBehavior.Strict);
            var bucket=MediaRevisionReplication.Bucket(Target);
            stats.Setup(x=>x.GetObjectOrNullAsync(bucket,It.IsAny<string>(),It.IsAny<CancellationToken>()))
                .ReturnsAsync(Stat("exists"));
            var plan=await MediaRevisionReplication.PreviewAsync(rows.Select(Described).ToArray(),Target,stats.Object,default);
            var files=new Mock<ICloudFileStorageClient>(MockBehavior.Strict);
            files.Setup(x=>x.ReadExistingFileAsync(bucket,"collision")).ReturnsAsync(InvokeResult<byte[]>.Create(new byte[]{3,2,1}));
            files.Setup(x=>x.ReadExistingFileAsync(bucket,"identical")).ReturnsAsync(InvokeResult<byte[]>.Create(Bytes));
            var provider=new Mock<ICollectionReplicationProvider>(MockBehavior.Strict);
            provider.Setup(x=>x.ApplyAsync(MediaRevisionReplication.Scope,It.IsAny<EntityHeader>(),It.IsAny<EntityHeader>(),
                It.Is<IReadOnlyList<BsonDocument>>(r=>r.Count==1 && r[0]["_id"].AsString=="good"),
                It.IsAny<IReadOnlyList<BsonDocument>>(),It.IsAny<ApplicationDataReplicationResult>(),It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ApplicationDataReplicationResult());
            var result=await plan.ApplyAsync(files.Object,(item,bytes,ct)=>throw new AssertFailedException("Existing objects must not be downloaded."),
                provider.Object,EntityHeader.Create(Target,"target"),EntityHeader.Create("user","user"),rows,Array.Empty<BsonDocument>(),default);
            Assert.IsTrue(result.Failed.ContainsKey("bad"));
            Assert.AreEqual(1,plan.Summary.Conflicts);
            Assert.IsFalse(result.Failed.ContainsKey("good"));
            Assert.AreEqual(0,plan.Summary.Copied);
            Assert.AreEqual(1,plan.Summary.AlreadyIdentical);
        }

        [TestMethod]
        public async Task ConditionalCreateRaceAndRetryVerifyExistingWithoutOverwrite()
        {
            var row=Legacy("race","same");
            var bucket=MediaRevisionReplication.Bucket(Target);
            var stats=new Mock<IS3AdminRepo>(MockBehavior.Strict);
            stats.SetupSequence(x=>x.GetObjectOrNullAsync(bucket,"same",It.IsAny<CancellationToken>()))
                .ReturnsAsync((S3AdminObjectInfo)null).ReturnsAsync(Stat("same"));
            var files=new Mock<ICloudFileStorageClient>(MockBehavior.Strict);
            files.Setup(x=>x.AddFileAsync(bucket,"same",It.IsAny<byte[]>(),"image/png",null,true))
                .ReturnsAsync(InvokeResult<Uri>.FromError("Already exists."));
            files.Setup(x=>x.ReadExistingFileAsync(bucket,"same")).ReturnsAsync(InvokeResult<byte[]>.Create(Bytes));
            var plan=await MediaRevisionReplication.PreviewAsync(new[]{Described(row)},Target,stats.Object,default);
            await plan.TransferAsync(files.Object,(item,bytes,ct)=>Task.FromResult(Download(item,bytes)),default);
            Assert.AreEqual(1,plan.Summary.AlreadyIdentical);
            Assert.AreEqual(0,plan.Summary.Failed.Count);
            var retry=await MediaRevisionReplication.PreviewAsync(new[]{Described(row)},Target,stats.Object,default);
            await retry.TransferAsync(files.Object,(item,bytes,ct)=>throw new AssertFailedException("Retry must not retransmit bytes."),default);
            Assert.AreEqual(1,retry.Summary.AlreadyIdentical);
            files.Verify(x=>x.AddFileAsync(bucket,"same",It.IsAny<byte[]>(),"image/png",null,true),Times.Once);
        }

        [TestMethod]
        public void CurrentLegacyFallbackUsesRevisionFingerprintAndBrokenRetainedRevisionFails()
        {
            var current=Revision("current","");
            var row=Row("fallback",new BsonDocument("CurrentRevision","current").Add("StorageReferenceName","root")
                .Add("ContentSha256","stale-root").Add("History",new BsonArray { current }));
            var selected=MediaRevisionReplication.Select(row);
            Assert.IsNull(selected.Error);
            Assert.AreEqual(Hash,selected.Objects.Single().ExpectedSha256);
            row["Payload"]["History"].AsBsonArray.Add(Revision("older",""));
            Assert.IsNotNull(MediaRevisionReplication.Select(row).Error);
        }

        [TestMethod]
        public async Task PartialResourceCopyIsRetainedButMetadataWaitsForRetry()
        {
            var row=Row("resource",new BsonDocument("CurrentRevision","current").Add("History",
                new BsonArray {Revision("current","a",thumbnail:"b")}));
            var record=Described(row);
            var bucket=MediaRevisionReplication.Bucket(Target);
            var stats=new Mock<IS3AdminRepo>(MockBehavior.Strict);
            stats.SetupSequence(x=>x.GetObjectOrNullAsync(bucket,"a",It.IsAny<CancellationToken>()))
                .ReturnsAsync((S3AdminObjectInfo)null).ReturnsAsync(Stat("a"));
            stats.Setup(x=>x.GetObjectOrNullAsync(bucket,"b",It.IsAny<CancellationToken>()))
                .ReturnsAsync((S3AdminObjectInfo)null);
            var files=new Mock<ICloudFileStorageClient>(MockBehavior.Strict);
            foreach (var key in new[]{"a","b"})
            {
                files.Setup(x=>x.AddFileAsync(bucket,key,It.IsAny<byte[]>(),"image/png",null,true))
                    .ReturnsAsync(InvokeResult<Uri>.Create(new Uri("https://example.com/stored")));
                files.Setup(x=>x.ReadExistingFileAsync(bucket,key)).ReturnsAsync(InvokeResult<byte[]>.Create(Bytes));
            }
            var provider=new Mock<ICollectionReplicationProvider>(MockBehavior.Strict);
            provider.Setup(x=>x.ApplyAsync(MediaRevisionReplication.Scope,It.IsAny<EntityHeader>(),It.IsAny<EntityHeader>(),
                It.IsAny<IReadOnlyList<BsonDocument>>(),It.IsAny<IReadOnlyList<BsonDocument>>(),It.IsAny<ApplicationDataReplicationResult>(),It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ApplicationDataReplicationResult());
            var target=EntityHeader.Create(Target,"target");
            var user=EntityHeader.Create("user","user");
            var plan=await MediaRevisionReplication.PreviewAsync(new[]{record},Target,stats.Object,default);
            var failed=await plan.ApplyAsync(files.Object,(item,bytes,ct)=>item.Key=="b"
                ? throw new InvalidOperationException("Source thumbnail unavailable.") : Task.FromResult(Download(item,bytes)),
                provider.Object,target,user,new[]{row},Array.Empty<BsonDocument>(),default);
            Assert.AreEqual(1,plan.Summary.Copied);
            Assert.IsTrue(failed.Failed.ContainsKey("resource"));
            provider.VerifyNoOtherCalls();

            var retry=await MediaRevisionReplication.PreviewAsync(new[]{record},Target,stats.Object,default);
            var applied=await retry.ApplyAsync(files.Object,(item,bytes,ct)=>{
                Assert.AreEqual("b",item.Key); Assert.IsTrue(bytes); return Task.FromResult(Download(item,bytes));
            },provider.Object,target,user,new[]{row},Array.Empty<BsonDocument>(),default);
            Assert.AreEqual(1,retry.Summary.Copied);
            Assert.AreEqual(1,retry.Summary.AlreadyIdentical);
            Assert.AreEqual(0,applied.Failed.Count);
            files.Verify(x=>x.AddFileAsync(bucket,"a",It.IsAny<byte[]>(),"image/png",null,true),Times.Once);
        }

        [TestMethod]
        public async Task LegacyStorageMimeIsNormalizedWithoutChangingVerifiedBytes()
        {
            var item=MediaRevisionReplication.Select(Legacy("legacy","key",false)).Objects.Single();
            var bucket=MediaRevisionReplication.Bucket(Source);
            var stats=new Mock<IS3AdminRepo>(MockBehavior.Strict);
            var stat=Stat("key"); stat.ContentType="png";
            stats.Setup(x=>x.GetObjectOrNullAsync(bucket,"key",It.IsAny<CancellationToken>())).ReturnsAsync(stat);
            var files=new Mock<ICloudFileStorageClient>(MockBehavior.Strict);
            files.Setup(x=>x.ReadExistingFileAsync(bucket,"key")).ReturnsAsync(InvokeResult<byte[]>.Create(Bytes));
            var described=(await MediaRevisionReplication.DescribeAsync(new[]{Legacy("legacy","key",false)},Source,stats.Object,default)).Single();
            Assert.AreEqual("image/png",described.Objects.Single().SourceType);
            var read=await MediaRevisionReplication.ReadSourceAsync(item,Source,stats.Object,files.Object,default);
            Assert.AreEqual("image/png",read.Fingerprint.ContentType);
            Assert.IsTrue(read.StorageContentTypeFallback);
            Assert.AreEqual(Hash,read.Fingerprint.Sha256);
            CollectionAssert.AreEqual(Bytes,read.Bytes);
            Assert.AreEqual("application/octet-stream",MediaRevisionReplication.NormalizeContentType("invalid",null));
            Assert.AreEqual("image/png",MediaRevisionReplication.NormalizeContentType("image/png","image/webp"));
        }

        [TestMethod]
        public async Task SourceReadReportsHeadAndBodyLengthMismatchWithoutAcceptingBytes()
        {
            var item=MediaRevisionReplication.Select(Legacy("legacy","key",false)).Objects.Single();
            var bucket=MediaRevisionReplication.Bucket(Source);
            var stats=new Mock<IS3AdminRepo>(MockBehavior.Strict);
            stats.Setup(x=>x.GetObjectOrNullAsync(bucket,"key",It.IsAny<CancellationToken>())).ReturnsAsync(Stat("key"));
            var files=new Mock<ICloudFileStorageClient>(MockBehavior.Strict);
            files.Setup(x=>x.ReadExistingFileAsync(bucket,"key")).ReturnsAsync(InvokeResult<byte[]>.Create(new byte[]{1,2}));
            var failure=await Assert.ThrowsExceptionAsync<MediaSourceVerificationException>(()=>MediaRevisionReplication.ReadSourceAsync(item,Source,stats.Object,files.Object,default));
            Assert.AreEqual("source-read-size-mismatch",failure.Code);
            StringAssert.Contains(failure.Message,"HEAD size 3");
        }

        [TestMethod]
        public async Task SourceReadVerifiesSizeAndHashAndUsesReadOnlyPath()
        {
            var item=MediaRevisionReplication.Select(Legacy("one","key")).Objects.Single();
            var bucket=MediaRevisionReplication.Bucket(Source);
            var stats=new Mock<IS3AdminRepo>(MockBehavior.Strict);
            stats.Setup(x=>x.GetObjectOrNullAsync(bucket,"key",It.IsAny<CancellationToken>())).ReturnsAsync(Stat("key"));
            var files=new Mock<ICloudFileStorageClient>(MockBehavior.Strict);
            files.SetupSequence(x=>x.ReadExistingFileAsync(bucket,"key"))
                .ReturnsAsync(InvokeResult<byte[]>.Create(Bytes)).ReturnsAsync(InvokeResult<byte[]>.Create(new byte[]{3,2,1}));
            var actual=await MediaRevisionReplication.ReadSourceAsync(item,Source,stats.Object,files.Object,default);
            Assert.AreEqual(Hash,actual.Fingerprint.Sha256);
            var mismatch=await Assert.ThrowsExceptionAsync<MediaSourceVerificationException>(()=>MediaRevisionReplication.ReadSourceAsync(item,Source,stats.Object,files.Object,default));
            Assert.AreEqual("source-hash-mismatch",mismatch.Code);
        }
    }
}
