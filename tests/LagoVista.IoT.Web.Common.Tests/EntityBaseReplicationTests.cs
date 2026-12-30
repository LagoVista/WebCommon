using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.CloudStorage.Storage.StorageProviders;
using LagoVista.Core.Attributes;
using LagoVista.Core.Models;
using LagoVista.IoT.Web.Common.Controllers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MongoDB.Bson;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.IoT.Web.Common.Tests
{
    [TestClass]
    public class EntityBaseReplicationTests
    {
        private const string Dev = "C8AD4589F26842E7A1AEFBAEFC979C9B";
        private const string Live = "AA2C0000000000000000000000000001";
        private const string Id = "6F21F18DC93B4A12B6857CCBBCC6A627";
        private const string Type = "AgentToolBoxFixture";
        private const string Scope = "entity-base:" + Type;
        private static EntityHeader Owner => EntityHeader.Create(Live, "LIVE");
        private static EntityHeader User => EntityHeader.Create(Id, "Operator");

        [PlatformDefinition]
        private class AgentToolBoxFixture : EntityBase { }
        [PlatformDefinition]
        private class ProtectedFixture : EntityBase { public string LlmApiKey { get; set; } }
        private class UserOwnedFixture : EntityBase { }

        private static EntityBaseReplicationProvider Provider() => new EntityBaseReplicationProvider(
            new MongoDocumentStorageConnectionSettings { DatabaseName = "test" }, null, new DocumentCollectionNameResolver());

        private static BsonDocument Row(string owner, bool visible, string text = "instructions") =>
            new BsonDocument("_id", Id).Add("EntityType", Type)
                .Add("OwnerOrganization", new BsonDocument("Id", owner))
                .Add("IsPublic", visible).Add("PublicPromotedBy", new BsonDocument("Id", owner))
                .Add("PublicPromotionDate", "2026-05-03").Add("Name", "Tools").Add("Key", "tools")
                .Add("Instructions", new BsonArray { text }).Add("LastUpdatedDate", visible ? "2026-05-01T12:00:00Z" : "2026-05-03T12:00:00Z")
                .Add("CreatedBy", new BsonDocument("Id", owner)).Add("CreationDate", "2026-01-01T00:00:00Z")
                .Add("AuditHistory", new BsonArray { "local history" }).Add("Revision", 4).Add("ETag", owner)
                .Add("IsDeleted", false);

        [TestMethod]
        public void PersistedEntityTypesNeedNoClrTypeOrAttributeRegistration()
        {
            var provider = Provider();
            Assert.IsTrue(provider.Handles(Scope));
            Assert.IsTrue(provider.Handles("entity-base:" + nameof(UserOwnedFixture)));
            Assert.IsTrue(provider.Handles("entity-base:" + nameof(ProtectedFixture)));
            Assert.IsTrue(provider.Handles("entity-base:UnregisteredType"));
            Assert.IsFalse(provider.Handles("entity-base:"));
            Assert.IsFalse(provider.Handles("product-catalog:fixture"));
            var filter = EntityBaseReplicationProvider.ScopeFilter(Type, Live);
            Assert.AreEqual(Live, filter["OwnerOrganization.Id"].AsString);
            Assert.AreEqual(Type, filter["EntityType"].AsString);
            Assert.IsFalse(filter.Contains("IsDeleted"));
        }

        [TestMethod]
        public void ReconciliationExcludesSoftDeletedManagedDefinitionsOnBothSidesOnly()
        {
            var provider=Provider();
            foreach(var owner in new[]{Dev,Live})
            {
                var filter=provider.InventoryScopeFilter(Scope,owner,null);
                Assert.AreEqual(owner,filter["OwnerOrganization.Id"].AsString);
                Assert.AreEqual(Type,filter["EntityType"].AsString);
                // $ne true includes false, null and missing legacy flags and excludes tombstones.
                Assert.AreEqual(new BsonDocument("$ne",true),filter["IsDeleted"].AsBsonDocument);
                var one=provider.InventoryScopeFilter(Scope,owner,new[]{Id});
                Assert.IsTrue(one.ToJson().Contains(Id));
                Assert.IsTrue(one.ToJson().Contains("IsDeleted"));
                Assert.IsFalse(provider.InventoryScopeFilter("tracked-entity-base:MediaResource",owner,null).Contains("IsDeleted"));
                Assert.IsFalse(EntityBaseReplicationProvider.ScopeFilter(Type,owner).Contains("IsDeleted"));
            }

            var row=new ReplicationIdentity { Id=Id,DeleteUrl="/api/department/"+Id };
            var before=ReplicationReconciliation.Compare(Scope,"etag",DateTimeOffset.UtcNow,
                Array.Empty<ReplicationIdentity>(),new[]{row},null);
            var confirmation=new ReplicationRemediationInput {
                RecordId=Id,ExpectedVersion=before.ManifestVersion,PreviewToken=before.PreviewToken };
            Assert.IsNotNull(ReplicationReconciliation.ConfirmRemoval(before,confirmation));
            // Once the native deletion sets the flag, the active inventory has no row:
            // reconciliation verifies the removal and cannot authorize a second delete.
            var after=ReplicationReconciliation.Compare(Scope,"etag",DateTimeOffset.UtcNow,
                Array.Empty<ReplicationIdentity>(),Array.Empty<ReplicationIdentity>(),null);
            Assert.IsTrue(after.IdentityParity);
            Assert.IsNull(ReplicationReconciliation.ConfirmRemoval(after,confirmation));
        }

        [TestMethod]
        public async Task DateOnlySelectionDoesNotCompareVisibilityAuditOrIcon()
        {
            var source=EntityBaseReplicationProvider.Envelope(Row(Dev,true).Add("Icon",new BsonDocument("Value","icon-ae-direction")),Dev);
            var local=EntityBaseReplicationProvider.Envelope(Row(Live,false).Add("Icon","icon-ae-direction"),Live);
            var manifest=new CollectionReplicationManifest { CollectionName=Scope,Enabled=true,LastSyncDate=new DateTime(2026,5,2,0,0,0,DateTimeKind.Utc) };
            var before=await CollectionReplicationController.CompareAsync(manifest,new[]{source},new[]{local},default,Live,Dev,Provider());
            Assert.AreEqual(0,before.Comparison.Updated.Count);
            manifest.LastSyncDate=new DateTime(2026,5,1,12,0,0,DateTimeKind.Utc);
            var after=await CollectionReplicationController.CompareAsync(manifest,new[]{source},new[]{local},default,Live,Dev,Provider());
            CollectionAssert.AreEqual(new[]{Id},after.Comparison.Updated);
            Assert.AreEqual(0,after.PotentialConflicts.Length);
        }

        [TestMethod]
        public void CompleteSourceDocumentRetainsAllOtherFieldsOnInsertAndUpdate()
        {
            var row=Row(Dev,true).Add("Icon",new BsonDocument("Value","icon-ae-direction"))
                .Add("LastUpdatedBy",new BsonDocument("Id",Dev)).Add("ReadinessStatus","ready")
                .Add("_storageVersion","source-token").Add("RatingsCount",7);
            var source=EntityBaseReplicationProvider.Envelope(row,Dev);
            var expected=(BsonDocument)row.DeepClone();
            expected["OwnerOrganization"]=new BsonDocument("Id",Live).Add("Text",Owner.Text);
            expected["CreatedBy"]=expected["LastUpdatedBy"]=new BsonDocument("Id",Id).Add("Text",User.Text);
            foreach(var current in new[]{null,Row(Live,false)})
                Assert.AreEqual(expected,EntityBaseReplicationProvider.BuildDocument(source,current,Owner,User,"test","ignored"));
            Assert.AreEqual(row,source["Payload"].AsBsonDocument);
        }

        [TestMethod]
        public void AgentContextRetiredCredentialsNeverCrossReplicationBoundary()
        {
            var fields = new[] { "AzureApiToken", "AzureApiTokenSecretId", "VectorDatabaseApiKey",
                "VectorDatabaseApiKeySecretId", "azureApiTokenSecretId" };
            var row = Row(Dev, true);
            row["EntityType"] = "AgentContext";
            foreach (var field in fields) row[field] = "fixture-only";

            var envelope = EntityBaseReplicationProvider.Envelope(row, Dev);
            var oldEnvelope = (BsonDocument)envelope.DeepClone();
            oldEnvelope["Payload"] = row.DeepClone();
            foreach (var field in fields)
            {
                Assert.IsFalse(envelope["Payload"].AsBsonDocument.Contains(field), field);
                Assert.IsTrue(row.Contains(field), field);
            }
            foreach (var source in new[] { envelope, oldEnvelope })
            {
                var copy = EntityBaseReplicationProvider.BuildDocument(source, null, Owner, User, "test", null);
                foreach (var field in fields) Assert.IsFalse(copy.Contains(field), field);
                Assert.AreEqual(row["Instructions"], copy["Instructions"]);
                Assert.AreEqual(row["Key"], copy["Key"]);
            }
        }

        [TestMethod]
        public void ConnectionProviderExportAndReplicationKeepCredentialsLocal()
        {
            var row = Row(Dev, true).Add("SecretId", "source-secret-id").Add("IsConfigured", true);
            row["EntityType"] = "ConnectionProvider";
            var envelope = EntityBaseReplicationProvider.Envelope(row, Dev);
            Assert.AreEqual(BsonNull.Value, envelope["Payload"]["SecretId"]);
            Assert.IsFalse(envelope["Payload"]["IsConfigured"].AsBoolean);
            Assert.AreEqual("source-secret-id", row["SecretId"].AsString);
            var initial = EntityBaseReplicationProvider.BuildDocument(envelope, null, Owner, User, "test", null);
            Assert.AreEqual(BsonNull.Value, initial["SecretId"]);
            Assert.IsFalse(initial["IsConfigured"].AsBoolean);
            Assert.AreEqual(Id, initial["_id"].AsString);
            Assert.AreEqual(row["Key"], initial["Key"]);
            var existing = (BsonDocument)initial.DeepClone();
            existing["SecretId"] = "destination-secret-id";
            existing["IsConfigured"] = true;
            var repeat = EntityBaseReplicationProvider.BuildDocument(envelope, existing, Owner, User, "test", null);
            Assert.AreEqual("destination-secret-id", repeat["SecretId"].AsString);
            Assert.IsTrue(repeat["IsConfigured"].AsBoolean);
        }

        [TestMethod]
        public async Task CompleteServerToServerPayloadPreservesNamedFieldsWithoutHeuristics()
        {
            const string type = "UnregisteredType";
            var row=Row(Dev,true).Add("Settings",new BsonDocument("ApiKey","fixture-only").Add("SecretReference",BsonNull.Value));
            row["EntityType"] = type;
            var envelope = EntityBaseReplicationProvider.Envelope(row, Dev);
            await Provider().ValidateAsync("entity-base:" + type, Owner, new[] { envelope }, Array.Empty<BsonDocument>(), default);
            var copy = EntityBaseReplicationProvider.BuildDocument(envelope, null, Owner, User, "test", "ignored");
            Assert.AreEqual(row["Settings"], copy["Settings"]);
            Assert.AreEqual(Live, copy["OwnerOrganization"]["Id"].AsString);
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
                Provider().ValidateAsync(Scope, Owner, new[] { envelope }, Array.Empty<BsonDocument>(), default));
        }
    }
}
