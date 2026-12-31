using LagoVista.IoT.Web.Common.Controllers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MongoDB.Bson;
using System;
using System.Linq;

namespace LagoVista.IoT.Web.Common.Tests
{
    [TestClass]
    public class CollectionReplicationReconciliationTests
    {
        private const string Scope="entity-base:VirtualTeamDepartment";
        private static ReplicationIdentity Row(string id, string version="1") =>
            new ReplicationIdentity { Id=id,Name=id,LastUpdatedDate=version,
                DeleteUrl="/api/department/"+id,ReviewUrl="/department/"+id };
        private static ReplicationReconciliationPreview Compare(ReplicationIdentity[] source, ReplicationIdentity[] live,
            string scope=Scope, string version="etag", string[] ids=null) =>
            ReplicationReconciliation.Compare(scope,version,DateTimeOffset.UtcNow,source,live,ids);
        private static ReplicationRemediationInput Confirm(ReplicationReconciliationPreview preview,string id) =>
            new ReplicationRemediationInput { RecordId=id,ExpectedVersion=preview.ManifestVersion,PreviewToken=preview.PreviewToken };

        [TestMethod]
        public void EqualCountsDoNotProveParity()
        {
            var p=Compare(new[]{Row("a"),Row("b")},new[]{Row("a"),Row("c")});
            Assert.AreEqual(2,p.DevRecordCount); Assert.AreEqual(2,p.LiveRecordCount);
            Assert.IsFalse(p.IdentityParity);
            Assert.AreEqual("b",p.DevOnly.Single().Id); Assert.IsNull(p.DevOnly.Single().DeleteUrl);
            Assert.AreEqual("c",p.LiveOnly.Single().Id);
            Assert.IsTrue(Compare(new[]{Row("a","old")},new[]{Row("a","new")}).IdentityParity);
        }

        [TestMethod]
        public void SourceUnavailableOrIncompleteIsNeverAnEmptyInventory()
        {
            var b=new ReplicationIdentityBatch { Collection=Scope,Owner="dev",Count=0,SourceTimestamp=DateTimeOffset.UtcNow };
            Assert.IsFalse(ReplicationReconciliation.MatchBatch(b,Scope,"dev",null));
            b.Records=Array.Empty<ReplicationIdentity>();
            Assert.IsTrue(ReplicationReconciliation.MatchBatch(b,Scope,"dev",null));
            Assert.IsFalse(ReplicationReconciliation.MatchBatch(b,Scope,"wrong",null));
            b.Records=new[]{Row("a")};
            Assert.IsFalse(ReplicationReconciliation.MatchBatch(b,Scope,"dev",null));
            b.Count=1;
            Assert.IsFalse(ReplicationReconciliation.MatchBatch(b,Scope,"dev",new[]{"b"}));
            b.Records=new[]{Row("a"),Row("a")}; b.Count=2;
            Assert.IsFalse(ReplicationReconciliation.MatchBatch(b,Scope,"dev",null));
        }

        [TestMethod]
        public void SourceReappearanceDestinationChangeOrManifestChangeRejectSingleRemoval()
        {
            var p=Compare(new[]{Row("a")},new[]{Row("a"),Row("b"),Row("c")});
            var input=Confirm(p,"b");
            Assert.AreEqual("b",ReplicationReconciliation.ConfirmRemoval(p,input).Id);
            Assert.IsNull(ReplicationReconciliation.ConfirmRemoval(p,Confirm(p,"a")));
            Assert.IsNull(ReplicationReconciliation.ConfirmRemoval(Compare(new[]{Row("a"),Row("b")},new[]{Row("a"),Row("b"),Row("c")}),input));
            Assert.IsNull(ReplicationReconciliation.ConfirmRemoval(Compare(new[]{Row("a")},new[]{Row("a"),Row("b","2"),Row("c")}),input));
            Assert.IsNull(ReplicationReconciliation.ConfirmRemoval(Compare(new[]{Row("a")},new[]{Row("a"),Row("b"),Row("c")},version:"changed"),input));
            Assert.IsNull(ReplicationReconciliation.ConfirmRemoval(p,Confirm(p,"absent")));
        }

        [TestMethod]
        public void AdditiveMembershipAndExplicitSelectionsNeverAuthorizeOutOfScopeRemoval()
        {
            foreach(var scope in new[]{"tracked-entity-base:MediaResource", "tracked-entity-base:MediaLibrary", ProducedArtifactReplicationProvider.Scope})
            {
                var p=Compare(Array.Empty<ReplicationIdentity>(),new[]{Row("b")},scope);
                Assert.IsNotNull(p.ScopeNotice);
                Assert.IsNull(ReplicationReconciliation.ConfirmRemoval(p,Confirm(p,"b")));
            }
            Assert.ThrowsException<InvalidOperationException>(()=>Compare(new[]{Row("a")},new[]{Row("b")},ids:new[]{"a"}));
            var selected=Compare(new[]{Row("a")},new[]{Row("a")},ids:new[]{"a"});
            Assert.IsTrue(selected.IdentityParity); Assert.IsNotNull(selected.ScopeNotice);
        }

        [TestMethod]
        public void OnlyMetadataAndTrustedSingleRecordPathsAreReturned()
        {
            var row=ReplicationReconciliation.Identity(new BsonDocument("_id","a").Add("Name","Connector")
                .Add("SecretId","fixture-secret").Add("IsConfigured",true).Add("LastUpdatedDate","2026-01-01"),"ConnectionProvider");
            Assert.AreEqual("Connector",row.Name);
            Assert.IsFalse(Newtonsoft.Json.JsonConvert.SerializeObject(row).Contains("fixture-secret"));
            Assert.IsFalse(ReplicationReconciliation.Projection().Contains("SecretId"));
            Assert.AreEqual("/api/department/a%2Fb",ReplicationReconciliation.NativeUrl("/api/department/{id}","a/b",true));
            Assert.IsNull(ReplicationReconciliation.NativeUrl("https://other/api/department/{id}","a",true));
            Assert.IsNull(ReplicationReconciliation.NativeUrl("/api/department/{id}?delete=true","a",true));
            Assert.IsNull(ReplicationReconciliation.NativeUrl(null,"a",true));
            Assert.AreEqual("/api/vteam/member/a",ReplicationReconciliation.NativeUrl("/api/vteam/member/{id}","a",true));
        }
    }
}
