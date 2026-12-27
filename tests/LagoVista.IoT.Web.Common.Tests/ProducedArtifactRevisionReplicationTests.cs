using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Storage.StorageProviders.File;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.Core.Models;
using LagoVista.Core.Validation;
using LagoVista.IoT.Web.Common.Controllers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MongoDB.Bson;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.IoT.Web.Common.Tests
{
    [TestClass]
    public sealed class ProducedArtifactRevisionReplicationTests
    {
        private const string Scope = ProducedArtifactReplicationProvider.Scope;
        private const string Id = "9A0263CE85643DBAAF967A6E7774668E";
        private const string Source = "C8AD4589F26842E7A1AEFBAEFC979C9B";
        private const string Target = "AA2C78499D0140A5A9CE4B7581EF9691";
        private static readonly byte[] Bytes = Encoding.UTF8.GetBytes("Résumé");
        private static string Hash => MediaRevisionReplication.Digest(Bytes);

        private static BsonDocument Row(string kind="canonical", string mode="blob", string mime="text/html", int version=3) =>
            new BsonDocument("_id", Id).Add("Organization", new BsonDocument("Id", Source))
                .Add("SampleKind", new BsonDocument("Id",kind)).Add("ContentStorageMode",new BsonDocument("Id",mode))
                .Add("ContentType",mime).Add("CurrentContentVersion",version)
                .Add("ContentLength",6).Add("ContentSha256",Hash)
                .Add("History",new BsonArray { new BsonDocument("ContentVersion",1).Add("ContentType","text/html")
                    .Add("ContentLength",6).Add("ContentSha256",Hash) });

        [TestMethod]
        public void UsesOnlyCommittedExactKeysAndAllThreeRoles()
        {
            var row=Row();
            var plan=ProducedArtifactRevisionReplication.Select(row);
            Assert.IsNull(plan.Error);
            CollectionAssert.AreEquivalent(new[] {
                Id+".0000000001.human.artifact", Id+".0000000001.model.json", Id+".0000000001.embedding.txt",
                Id+".0000000003.human.artifact", Id+".0000000003.model.json", Id+".0000000003.embedding.txt"
            },plan.Objects.Select(x=>x.Key).ToArray());
            Assert.IsNull(ProducedArtifactRevisionReplication.Resolve(row,Id+".0000000002.human.artifact"));
            Assert.IsNull(ProducedArtifactRevisionReplication.Resolve(row,Id+".0000000004.model.json"));
            Assert.IsNull(ProducedArtifactRevisionReplication.Resolve(row,"arbitrary-object"));
            Assert.AreEqual("human",ProducedArtifactRevisionReplication.Resolve(row,Id+".0000000003.human.artifact").Role);
            Assert.AreEqual(6L,ProducedArtifactRevisionReplication.Resolve(row,Id+".0000000003.human.artifact").ExpectedCharacterCount.Value);
            Assert.IsNull(ProducedArtifactRevisionReplication.Resolve(row,Id+".0000000003.human.artifact").ExpectedSize);
        }

        [TestMethod]
        public void DoesNotCopyExecutionArtifactsExternalInlineOrVideoBytes()
        {
            Assert.IsNotNull(ProducedArtifactRevisionReplication.Select(Row(kind:"notapplicable")).Error);
            Assert.AreEqual(0,ProducedArtifactRevisionReplication.Select(Row(mode:"inline")).Objects.Count);
            Assert.AreEqual(0,ProducedArtifactRevisionReplication.Select(Row(mode:"external")).Objects.Count);
            Assert.AreEqual(0,ProducedArtifactRevisionReplication.Select(Row(mime:"video/mp4")).Objects.Count);
            Assert.IsNotNull(ProducedArtifactRevisionReplication.Select(Row(version:0)).Error);
        }

        [TestMethod]
        public async Task ReadSourceUsesArtifactBucketAndCharacterCountNotByteLength()
        {
            var item=ProducedArtifactRevisionReplication.Select(Row()).Objects.First(x=>x.Role=="human");
            var bucket=ProducedArtifactRevisionReplication.Bucket(Source);
            Assert.AreEqual("producedartifacts"+Source.ToLowerInvariant(),bucket);
            var stats=new Mock<IS3AdminRepo>(MockBehavior.Strict);
            stats.Setup(x=>x.GetObjectOrNullAsync(bucket,item.Key,It.IsAny<CancellationToken>()))
                .ReturnsAsync(new S3AdminObjectInfo { Key=item.Key, SizeBytes=Bytes.LongLength, ContentType="text/html" });
            var files=new Mock<ICloudFileStorageClient>(MockBehavior.Strict);
            files.Setup(x=>x.ReadExistingFileAsync(bucket,item.Key)).ReturnsAsync(InvokeResult<byte[]>.Create(Bytes));
            var verified=await MediaRevisionReplication.ReadSourceAsync(item,Source,stats.Object,files.Object,default,Scope);
            Assert.AreEqual(Bytes.LongLength,verified.Fingerprint.Size);
            Assert.AreEqual(Hash,verified.Fingerprint.Sha256);
            item.ExpectedCharacterCount=7;
            var ex=await Assert.ThrowsExceptionAsync<MediaSourceVerificationException>(
                ()=>MediaRevisionReplication.ReadSourceAsync(item,Source,stats.Object,files.Object,default,Scope));
            Assert.AreEqual("source-character-count-mismatch",ex.Code);
        }

        [TestMethod]
        public async Task CopiesOnlyMissingRolesBeforeApplyingSampleManifest()
        {
            var row=Row();
            var described=ProducedArtifactRevisionReplication.Select(row);
            foreach(var item in described.Objects) { item.SourceSize=Bytes.Length; item.SourceType=item.ContentType; }
            Assert.IsTrue(MediaRevisionReplication.MatchesSelection(new[]{ row },new[]{ described },Scope));
            var bucket=ProducedArtifactRevisionReplication.Bucket(Target);
            var stats=new Mock<IS3AdminRepo>(MockBehavior.Strict);
            stats.Setup(x=>x.GetObjectOrNullAsync(bucket,It.IsAny<string>(),It.IsAny<CancellationToken>()))
                .ReturnsAsync((S3AdminObjectInfo)null);
            // Human content from the current revision is already present.
            var existing=described.Objects.Single(x=>x.Key==Id+".0000000003.human.artifact");
            stats.Setup(x=>x.GetObjectOrNullAsync(bucket,existing.Key,It.IsAny<CancellationToken>()))
                .ReturnsAsync(new S3AdminObjectInfo { Key=existing.Key,SizeBytes=Bytes.Length,ContentType="text/html" });
            var plan=await MediaRevisionReplication.PreviewAsync(new[]{described},Target,stats.Object,default,Scope);
            Assert.AreEqual(6,plan.Summary.RequiredObjects);
            Assert.AreEqual(2,plan.Summary.CommittedVersions.Value);
            Assert.AreEqual(5,plan.Summary.MissingAtDestination);
            var files=new Mock<ICloudFileStorageClient>(MockBehavior.Strict);
            var copied=0;
            files.Setup(x=>x.AddFileAsync(bucket,It.IsAny<string>(),It.IsAny<byte[]>(),It.IsAny<string>(),null,true))
                .Callback(()=>copied++)
                .ReturnsAsync(InvokeResult<Uri>.Create(new Uri("https://example.com/stored")));
            files.Setup(x=>x.ReadExistingFileAsync(bucket,It.IsAny<string>())).ReturnsAsync(InvokeResult<byte[]>.Create(Bytes));
            var provider=new Mock<ICollectionReplicationProvider>(MockBehavior.Strict);
            provider.Setup(x=>x.ApplyAsync(Scope,It.IsAny<EntityHeader>(),It.IsAny<EntityHeader>(),
                It.IsAny<IReadOnlyList<BsonDocument>>(),It.IsAny<IReadOnlyList<BsonDocument>>(),
                It.IsAny<ApplicationDataReplicationResult>(),It.IsAny<CancellationToken>()))
                .Callback(()=>Assert.AreEqual(5,copied)).ReturnsAsync(new ApplicationDataReplicationResult());
            var result=await plan.ApplyAsync(files.Object,(item,bytes,ct)=>{
                Assert.IsTrue(bytes);
                return Task.FromResult(new MediaObjectRead { Bytes=Bytes,Fingerprint=new MediaObjectFingerprint {
                    ResourceId=item.ResourceId,Key=item.Key,Size=Bytes.LongLength,Sha256=Hash,ContentType=item.ContentType }});
            },provider.Object,EntityHeader.Create(Target,"target"),EntityHeader.Create("user","user"),
                new[]{row},Array.Empty<BsonDocument>(),default);
            Assert.AreEqual(0,result.Failed.Count);
            Assert.AreEqual(5,plan.Summary.Copied);
            Assert.AreEqual(1,plan.Summary.AlreadyIdentical);
            files.Verify(x=>x.AddFileAsync(bucket,existing.Key,It.IsAny<byte[]>(),It.IsAny<string>(),null,true),Times.Never);
        }
    }
}
