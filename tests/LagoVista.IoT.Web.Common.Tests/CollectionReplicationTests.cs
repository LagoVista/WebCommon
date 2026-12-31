using Microsoft.Extensions.Configuration;
using LagoVista.IoT.Web.Common.Controllers;
using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using Microsoft.AspNetCore.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Collections.Generic;
using Moq;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.IoT.Web.Common.Tests
{
    [TestClass]
    public class CollectionReplicationTests
    {
        [TestMethod]
        public void ScheduleHonorsDefaultsOrderAndManualOnlyManifests()
        {
            var rows = new[] {
                new CollectionReplicationManifest { Enabled=true, CollectionName="child", SyncOrder=20 },
                new CollectionReplicationManifest { Enabled=true, CollectionName="parent", SyncOrder=10 },
                new CollectionReplicationManifest { Enabled=true, CollectionName="manual", AutoSyncEnabled=false },
                new CollectionReplicationManifest { CollectionName="disabled" }
            };
            CollectionAssert.AreEqual(new[]{rows[1],rows[0]},new List<CollectionReplicationManifest>(CollectionSyncJob.SelectManifests(rows,false)));
            CollectionAssert.AreEqual(new[]{rows[2],rows[1],rows[0]},new List<CollectionReplicationManifest>(CollectionSyncJob.SelectManifests(rows,true)));
        }

        private sealed class FixtureController : CollectionReplicationController
        {
            private readonly IMongoDatabase db;
            public FixtureController(IApplicationDataStore store,IWebHostEnvironment env,IMongoDatabase database)
                : base(store,env,null,null,Settings(),null,null) { db=database; }
            protected override IMongoDatabase Database()=>db;
        }

        private static IAsyncCursor<T> Rows<T>(params T[] values)
        {
            var cursor=new Mock<IAsyncCursor<T>>();
            cursor.SetupGet(x=>x.Current).Returns(values);
            cursor.SetupSequence(x=>x.MoveNextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true).ReturnsAsync(false);
            return cursor.Object;
        }

        private static IMongoDatabase Inventory(params string[] extra)
        {
            var db=new Mock<IMongoDatabase>(MockBehavior.Strict);
            var rows=new Mock<IMongoCollection<BsonDocument>>();
            db.Setup(x=>x.ListCollectionNamesAsync(It.IsAny<ListCollectionNamesOptions>(),It.IsAny<CancellationToken>()))
                .Returns(()=>Task.FromResult(Rows(new List<string>(extra) { "RegistryModelRecord","IntelligenceRegistryRecord","InstitutionalGlossaryTerm",
                    "DevOpsCredential","CollectionReplicationRun","SecretDefinition","AgentSessionStorageRecord","bad/path" }.ToArray())));
            db.Setup(x=>x.GetCollection<BsonDocument>(It.IsAny<string>(),It.IsAny<MongoCollectionSettings>())).Returns(rows.Object);
            rows.Setup(x=>x.FindAsync<BsonDocument>(It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<FindOptions<BsonDocument,BsonDocument>>(),It.IsAny<CancellationToken>()))
                .Returns(()=>Task.FromResult(Rows(new BsonDocument("_id","fixture"))));
            return db.Object;
        }

        [TestMethod]
        public async Task PlatformDataAndNewNamesNeedNoCatalogEntry()
        {
            var names = new[] {
                "AmbassadorDefinition", "VisitorEngagementPolicy", "VisitorConversationFlowState",
                "VisitorConversationFlowTransitionDefinition", "ConversationFlowDefinition", "ConversationFlowState",
                "ConversationFlowTransitionDefinition", "SopStateTemplateDefinition", "ArtifactMapperDefinition",
                "ArtifactPurposeClusterSet", "GradingQualityStandardDocument", "GradingSpecificationDocument",
                "EntityImprovementSpecificationDocument", "Dashboard", "TurnLibrary", "AuthScenarioDefinition",
                "MbsPersonaDefinition", "TokenPricing", "future-products.v2", "2027 Rates", "UserGuide",
                "InstitutionalGlossaryTerm", "DevOpsCredential", "SecretDefinition", "AgentSessionStorageRecord", "Workstream"
            };
            var env = new Mock<IWebHostEnvironment>();
            env.SetupGet(x=>x.EnvironmentName).Returns("DEV");
            var store = new Mock<IApplicationDataStore>(MockBehavior.Strict);
            store.Setup(x=>x.GetAsync<CollectionReplicationManifest>(It.IsAny<StorageKey>(),It.IsAny<CancellationToken>()))
                .ReturnsAsync((CollectionReplicationManifest)null);
            store.Setup(x=>x.InsertAsync(It.IsAny<CollectionReplicationManifest>(),It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            var api = new FixtureController(store.Object,env.Object,Inventory(names));
            var discovered = (await api.CollectionsAsync()).Result;
            var ids = new HashSet<string>();
            foreach (var name in names)
            {
                CollectionAssert.Contains(discovered,name);
                var saved = await api.SaveAsync(new ReplicationSettingsInput { CollectionName=name,Enabled=true,
                    RecordIds=Array.Empty<string>(),ExcludedFields=Array.Empty<string>() });
                Assert.IsTrue(saved.Successful,name);
                Assert.AreEqual(name,saved.Result.CollectionName);
                Assert.IsTrue(ids.Add(saved.Result.Id.ToString()),name);
            }
        }

        [TestMethod]
        public async Task DiscoveryAndSingleCallApprovalUseScopedInventory()
        {
            var env=new Mock<IWebHostEnvironment>();
            env.SetupGet(x=>x.EnvironmentName).Returns("DEV");
            var store=new Mock<IApplicationDataStore>(MockBehavior.Strict);
            var api=new FixtureController(store.Object,env.Object,Inventory());
            CollectionAssert.AreEquivalent(new[]{"RegistryModelRecord","IntelligenceRegistryRecord","InstitutionalGlossaryTerm",
                "DevOpsCredential","AgentSessionStorageRecord","SecretDefinition"},(await api.CollectionsAsync()).Result);
            foreach(var name in new[]{"CollectionReplicationRun","CollectionReplicationManifest","ApplicationDataReplicationManifest","_inventory","system.views","bad/path"})
            {
                Assert.IsFalse((await api.SaveAsync(new ReplicationSettingsInput { CollectionName=name,
                    RecordIds=Array.Empty<string>(),ExcludedFields=Array.Empty<string>() })).Successful);
                Assert.IsFalse((await api.HistoryAsync(name)).Successful);
                Assert.IsFalse((await api.InventoryAsync(name)).Successful);
            }
            store.Setup(x=>x.GetAsync<CollectionReplicationManifest>(It.IsAny<StorageKey>(),It.IsAny<CancellationToken>()))
                .ReturnsAsync((CollectionReplicationManifest)null);
            store.Setup(x=>x.InsertAsync(It.IsAny<CollectionReplicationManifest>(),It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            var request=new ReplicationSettingsInput { Enabled=true,CollectionName="IntelligenceRegistryRecord",RecordIds=Array.Empty<string>(),ExcludedFields=Array.Empty<string>() };
            var saved=await api.SaveAsync(request);
            Assert.IsTrue(saved.Successful);
            Assert.AreEqual(request.CollectionName,saved.Result.CollectionName);
            Assert.IsTrue(saved.Result.Enabled);
            request.CollectionName="MissingDefinition";
            Assert.IsFalse((await api.SaveAsync(request)).Successful);
            request.CollectionName="RegistryModelRecord";
            var registry=await api.SaveAsync(request);
            Assert.AreNotEqual(registry.Result.Id,saved.Result.Id);
            Assert.AreEqual("B04E555AFCC84DD2A759B99E8C91DC64",registry.Result.Id.ToString().ToUpperInvariant());
        }

        [TestMethod]
        public async Task ProviderScopeCountCanUseExplicitRecordIds()
        {
            var provider = new Mock<ICollectionReplicationProvider>(MockBehavior.Strict);
            var org = LagoVista.Core.Models.EntityHeader.Create(Owner, "Software Logistics");
            var scope = "entity-base:AgentContext";
            var ids = new[] { "fixture" };
            provider.Setup(x=>x.ReadIdsAsync(scope,org,ids,It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyList<BsonDocument>)new[] { new BsonDocument("_id","fixture") });
            provider.Setup(x=>x.CountAsync(scope,org,It.IsAny<CancellationToken>())).ReturnsAsync(4);
            Assert.AreEqual(1,await CollectionReplicationController.CountProviderScopeAsync(provider.Object,scope,org,ids,default));
            Assert.AreEqual(4,await CollectionReplicationController.CountProviderScopeAsync(provider.Object,scope,org,Array.Empty<string>(),default));
            provider.Verify(x=>x.ReadIdsAsync(scope,org,ids,It.IsAny<CancellationToken>()),Times.Once);
            provider.Verify(x=>x.CountAsync(scope,org,It.IsAny<CancellationToken>()),Times.Once);
        }

        [TestMethod]
        public void RegistryHistoryReportsChangesAndFailuresSeparately()
        {
            var date = new DateTime(2026,12,27,9,57,11,DateTimeKind.Utc);
            var row = new BsonDocument("StartedUtc",date).Add("Created",new BsonArray{"a"})
                .Add("Updated",new BsonArray{"b"}).Add("DestinationOnly",new BsonArray{"c"})
                .Add("Unchanged",22).Add("Failed",new BsonArray{new BsonDocument("Id","d").Add("Reason","conflict")});
            var run = RegistrySyncRun.FromJournal(row);
            Assert.AreEqual(date,run.StartedUtc);
            Assert.AreEqual("Sync",run.Action);
            Assert.IsNull(run.DevRecordCount);
            Assert.IsNull(run.LiveRecordCount);
            Assert.AreEqual(0,run.PotentialConflicts.Length);
            Assert.AreEqual("a",run.Created[0]);
            Assert.AreEqual("b",run.Updated[0]);
            Assert.AreEqual("c",run.DestinationOnly[0]);
            Assert.AreEqual(22,run.Unchanged);
            Assert.AreEqual("conflict",run.Failed["d"]);
        }

        [TestMethod]
        public async Task DevCheckRecordsScopedInventoryAndNeverReplicates()
        {
            var env=new Mock<IWebHostEnvironment>();
            env.SetupGet(x=>x.EnvironmentName).Returns("DEV");
            var manifest=new CollectionReplicationManifest {
                CollectionName="RegistryModelRecord", ETag="v1", Enabled=true,
                Organization=LagoVista.Core.Models.EntityHeader.Create(Owner,"Software Logistics"),
                RecordIds=new[]{"fixture"}, LastSyncDate=DateTime.UtcNow.AddDays(-1)
            };
            var saved=manifest.LastSyncDate;
            var store=new Mock<IApplicationDataStore>(MockBehavior.Strict);
            store.Setup(x=>x.GetAsync<CollectionReplicationManifest>(It.IsAny<StorageKey>(),It.IsAny<CancellationToken>()))
                .ReturnsAsync(manifest);
            store.Setup(x=>x.UpdateAsync(manifest,It.IsAny<CancellationToken>()))
                .Callback(()=>manifest.ETag="v2").Returns(Task.CompletedTask);
            var db=new Mock<IMongoDatabase>(MockBehavior.Strict);
            var records=new Mock<IMongoCollection<BsonDocument>>(MockBehavior.Strict);
            var journal=new Mock<IMongoCollection<BsonDocument>>();
            db.Setup(x=>x.GetCollection<BsonDocument>(manifest.CollectionName,It.IsAny<MongoCollectionSettings>())).Returns(records.Object);
            db.Setup(x=>x.GetCollection<BsonDocument>("CollectionReplicationRun",It.IsAny<MongoCollectionSettings>())).Returns(journal.Object);
            records.Setup(x=>x.CountDocumentsAsync(It.IsAny<FilterDefinition<BsonDocument>>(),It.IsAny<CountOptions>(),It.IsAny<CancellationToken>()))
                .ReturnsAsync(1L);
            BsonDocument logged=null;
            journal.Setup(x=>x.InsertOneAsync(It.IsAny<BsonDocument>(),It.IsAny<InsertOneOptions>(),It.IsAny<CancellationToken>()))
                .Callback<BsonDocument,InsertOneOptions,CancellationToken>((row,o,ct)=>logged=row).Returns(Task.CompletedTask);
            journal.Setup(x=>x.DeleteManyAsync(It.IsAny<FilterDefinition<BsonDocument>>(),It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DeleteResult.Acknowledged(0));
            var controller=new FixtureController(store.Object,env.Object,db.Object);
            var result=await controller.CheckAsync(manifest.CollectionName);
            Assert.IsTrue(result.Successful);
            Assert.AreEqual(1, result.Result.DevRecordCount);
            Assert.IsNull(result.Result.LiveRecordCount);
            Assert.AreEqual("v2", result.Result.ManifestVersion);
            Assert.IsNotNull(manifest.LastCheckedDate);
            Assert.AreEqual(saved,manifest.LastSyncDate);
            Assert.IsNull(manifest.LastAppliedDate);
            Assert.IsNotNull(logged);
            var run=RegistrySyncRun.FromJournal(logged);
            Assert.AreEqual("Inventory",run.Action);
            Assert.AreEqual(1,run.DevRecordCount);
            Assert.IsNull(run.LiveRecordCount);
            Assert.AreEqual(0,run.Created.Length);
            Assert.AreEqual(0,run.Updated.Length);
            records.Verify(x=>x.CountDocumentsAsync(It.IsAny<FilterDefinition<BsonDocument>>(),It.IsAny<CountOptions>(),It.IsAny<CancellationToken>()),Times.Once);
            store.Verify(x=>x.UpdateAsync(manifest,It.IsAny<CancellationToken>()),Times.Once);
        }

        [TestMethod]
        public async Task ManualSyncRequiresCoordinatorAndConfirmation()
        {
            var env = new Mock<IWebHostEnvironment>();
            env.SetupGet(x=>x.EnvironmentName).Returns("DEV");
            var controller = new CollectionReplicationController(null,env.Object,null,null,Settings(),null,null);
            Assert.IsFalse((await controller.SyncAsync("RegistryModelRecord", new SyncConfirmation { ExpectedVersion="a", PreviewToken="b" })).Successful);
            Assert.IsFalse((await controller.SyncAsync("RegistryModelRecord", null)).Successful);
        }

        [TestMethod]
        public void SignedExportPathMatchesHttpRequestForProductScopesAndOrdinaryCollections()
        {
            const string path = "/api/collection-replication/export/";
            var root = new Uri("https://dev.example.invalid");
            const string scope = "product-catalog:2547F4E516F44F95BBE9D16194216B5E:aba07024-bed3-4874-888a-c3b62b4e0143";
            var productUri = new Uri(root,path+Uri.EscapeDataString(scope));
            // The old signer used the raw escaped URI, while ASP.NET exposes the colon.
            Assert.AreNotEqual(path+scope,productUri.PathAndQuery);
            Assert.AreEqual(path+scope,CollectionReplicationController.SignedExportPathAndQuery(productUri));
            foreach(var collection in new[]{"RegistryModelRecord","IntelligenceRegistryRecord","2027 Rates","Café","Rate%20Name",scope})
            {
                var uri = new Uri(root,path+Uri.EscapeDataString(collection));
                var request = new Microsoft.AspNetCore.Http.DefaultHttpContext().Request;
                request.Path = Microsoft.AspNetCore.Http.PathString.FromUriComponent(uri.AbsolutePath);
                request.QueryString = new Microsoft.AspNetCore.Http.QueryString(uri.Query);
                Assert.AreEqual($"{request.Path}{request.QueryString}",CollectionReplicationController.SignedExportPathAndQuery(uri));
            }
            Assert.AreEqual(path+"RegistryModelRecord",CollectionReplicationController.SignedExportPathAndQuery(new Uri(root,path+"RegistryModelRecord")));
            Assert.AreEqual(path+"2027%20Rates",CollectionReplicationController.SignedExportPathAndQuery(new Uri(root,path+"2027%20Rates")));
            var windowUri=new Uri(root,path+Uri.EscapeDataString(scope)+"?since="+Uri.EscapeDataString("2026-12-27T13:44:53.006+00:00")+"&recordIds=fixture");
            Assert.AreEqual(path+scope+windowUri.Query,CollectionReplicationController.SignedExportPathAndQuery(windowUri));
        }

        [TestMethod]
        public void SnapshotConfirmationTracksScopeAndVersion()
        {
            var m = new CollectionReplicationManifest { ETag="one", RecordIds=new[]{"a"} };
            var a = new BsonDocument("_id","a");
            var b = new BsonDocument("_id","b");
            var empty = Array.Empty<BsonDocument>();
            string Token() => CollectionReplicationController.SnapshotToken(m,new[]{a,b},empty);
            var first = Token();
            b["value"]=1;
            Assert.AreEqual(first,Token());
            a["value"]=2;
            Assert.AreEqual(first,Token());
            a["LastUpdatedDate"]="2026-12-01T00:00:00Z";
            Assert.AreNotEqual(first,Token());
            var second=Token();
            m.ETag="two";
            Assert.AreNotEqual(second,Token());
            Assert.AreNotEqual(Token(),CollectionReplicationController.SnapshotToken(m,new[]{a,b},new[]{a}));
        }

        [TestMethod]
        public async Task PullRequiresConfiguredCoordinatorAndExportRequiresSignature()
        {
            var env = new Mock<IWebHostEnvironment>();
            env.SetupGet(x=>x.EnvironmentName).Returns("DEV");
            var config = Settings();
            var controller = new CollectionReplicationController(null,env.Object,null,null,config, null, null);
            Assert.IsFalse((await controller.PullAsync("RegistryModelRecord")).Successful);
            env.SetupGet(x=>x.EnvironmentName).Returns("Production");
            config["DefinitionRelease:Mode"]="Coordinator";
            config["DefinitionRelease:DevBaseUrl"]="https://dev.example.invalid";
            Assert.IsFalse((await controller.PullAsync("RegistryModelRecord")).Successful);
            Assert.IsTrue(Attribute.IsDefined(typeof(CollectionReplicationExportController),typeof(RequireSignedRequestAttribute)));
        }

        [TestMethod]
        public void ReplicationToolsMeetApiHostDiscoveryRequirements()
        {
            var type = typeof(CollectionReplicationController);
            Assert.IsTrue(typeof(LagoVistaBaseController).IsAssignableFrom(type));
            var count = 0;
            foreach (var method in type.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly))
            {
                var marker = (LagoVista.IoT.Web.Common.Attributes.McpEndpointAttribute)Attribute.GetCustomAttribute(method, typeof(LagoVista.IoT.Web.Common.Attributes.McpEndpointAttribute));
                if (marker == null) continue;
                Assert.AreEqual("replication", marker.FamilyId, method.Name);
                count++;
                foreach (var parameter in method.GetParameters())
                    Assert.IsFalse(parameter.IsDefined(typeof(Microsoft.AspNetCore.Mvc.FromServicesAttribute), true));
            }
            Assert.AreEqual(14, count);
            var indexPrepare=type.GetMethod(nameof(CollectionReplicationController.PrepareSampleIndexAsync));
            Assert.IsTrue(Attribute.IsDefined(indexPrepare,typeof(LagoVista.IoT.Web.Common.Attributes.McpEndpointAttribute)));
            Assert.IsTrue(Attribute.IsDefined(indexPrepare,typeof(Microsoft.AspNetCore.Mvc.HttpPostAttribute)));
            Assert.IsTrue(Attribute.IsDefined(type.GetMethod(nameof(CollectionReplicationController.TrackedMediaInventoryAsync)), typeof(LagoVista.IoT.Web.Common.Attributes.McpEndpointAttribute)));
            var verify=type.GetMethod(nameof(CollectionReplicationController.VerifyTrackedMediaAsync));
            var endpoint=(LagoVista.IoT.Web.Common.Attributes.McpEndpointAttribute)Attribute.GetCustomAttribute(verify,typeof(LagoVista.IoT.Web.Common.Attributes.McpEndpointAttribute));
            Assert.IsNotNull(endpoint);
            Assert.IsTrue(endpoint.DevOnly);
            Assert.IsTrue(Attribute.IsDefined(verify,typeof(Microsoft.AspNetCore.Mvc.HttpGetAttribute)));
            Assert.IsTrue(Attribute.IsDefined(type.GetMethod(nameof(CollectionReplicationController.BootstrapTrackedAsync)), typeof(LagoVista.IoT.Web.Common.Attributes.McpEndpointAttribute)));
        }

        private static IConfiguration Settings()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
            config["DefinitionRelease:DevOrganizationId"]=Owner;
            return config;
        }
        private const string Owner = "C8AD4589F26842E7A1AEFBAEFC979C9B";
        [TestMethod]
        public async Task PreviewSelectsOnlySourceDatesWithoutChangingWatermark()
        {
            var manifest = new CollectionReplicationManifest { Enabled = true, CollectionName = "RegistryModelRecord", LastSyncDate = new DateTime(2026,12,2,0,0,0,DateTimeKind.Utc) };
            var date = manifest.LastSyncDate;
            BsonDocument Row(string id, int day) => new BsonDocument {
                {"_id", id}, {"Organization", new BsonDocument("Id", Owner)}, {"LastUpdatedDate", $"2026-12-{day:00}T00:00:00Z"} };
            var preview = await CollectionReplicationController.CompareAsync(manifest,
                new[] { Row("model", 1), Row("new", 1), Row("same", 1), Row("changed", 3) },
                new[] { Row("model", 2), Row("extra", 1), Row("same", 1), Row("changed", 1) }, default, Owner, Owner);
            Assert.IsTrue(preview.Comparison.IsPreview);
            Assert.AreEqual(0,preview.PotentialConflicts.Length);
            Assert.AreEqual(0,preview.Comparison.DestinationOnly.Count);
            Assert.AreEqual(0,preview.Comparison.Created.Count);
            Assert.AreEqual(0,preview.Comparison.Unchanged.Count);
            CollectionAssert.AreEqual(new[]{"changed"},preview.Comparison.Updated);
            Assert.AreEqual(date, manifest.LastSyncDate);
        }

        [TestMethod]
        public async Task LocalPreviewRemapsOwnerAndRejectsPartialAndForeignInput()
        {
            const string target = "11111111111111111111111111111111";
            BsonDocument Row(string id, string org) => new BsonDocument {
                { "_id", id }, { "Organization", new BsonDocument("Id", org) }, { "Term", "Department" } };
            var manifest = new CollectionReplicationManifest { Enabled=true, CollectionName="RegistryModelRecord" };
            var local = Row("term", target);
            var result = await CollectionReplicationController.CompareAsync(manifest, new[] { Row("term", Owner) },
                new[] { local, Row("extra", target), Row("outside", "other") }, default, target, Owner);
            CollectionAssert.AreEqual(new[] { "term" }, result.Comparison.Updated);
            Assert.AreEqual(0,result.Comparison.DestinationOnly.Count);
            Assert.AreEqual(target, local["Organization"]["Id"].AsString);
            var env = new Mock<IWebHostEnvironment>();
            env.SetupGet(x=>x.EnvironmentName).Returns("DEV");
            var controller = new CollectionReplicationController(null, env.Object, null, null, Settings(), null, null);
            var input = new DestinationPreviewInput { CollectionName=manifest.CollectionName,
                FullSourceJson=new[] { Row("term", Owner).ToJson() }, SourceInventoryCount=2 };
            Assert.IsFalse((await controller.DestinationPreviewAsync(input)).Successful);
            input.SourceInventoryCount=1;
            input.FullSourceJson=new[] { Row("term", "foreign").ToJson() };
            Assert.IsFalse((await controller.DestinationPreviewAsync(input)).Successful);
        }

        [TestMethod]
        public async Task ManifestOnlyWritesRespectVersionAndReset()
        {
            var store = new Mock<IApplicationDataStore>(MockBehavior.Strict);
            var env = new Mock<IWebHostEnvironment>();
            env.SetupGet(x => x.EnvironmentName).Returns("DEV");
            var controller = new FixtureController(store.Object,env.Object,Inventory());
            var item = new CollectionReplicationManifest { CollectionName="RegistryModelRecord", ETag="v1", LastSyncDate=DateTime.UtcNow };
            var date = item.LastSyncDate;
            item.DisplayName="Model Registry";
            item.LastCheckedDate=DateTime.UtcNow;
            item.DevRecordCount=25;
            item.LiveRecordCount=25;
            store.Setup(x => x.GetAsync<CollectionReplicationManifest>(It.IsAny<StorageKey>(), It.IsAny<CancellationToken>())).ReturnsAsync(item);
            store.Setup(x => x.UpdateAsync(item, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            var request = new ReplicationSettingsInput { CollectionName=item.CollectionName, ExpectedVersion="old",
                Enabled=true, RecordIds=Array.Empty<string>(), ExcludedFields=Array.Empty<string>() };
            Assert.IsFalse((await controller.SaveAsync(request)).Successful);
            request.ExpectedVersion="v1";
            Assert.IsTrue((await controller.SaveAsync(request)).Successful);
            Assert.AreEqual(date, item.LastSyncDate);
            Assert.AreEqual("Model Registry",item.DisplayName);
            Assert.AreEqual(25,item.LiveRecordCount);
            request.DisplayName=" Friendly name ";
            request.RecordIds = new[] { "term" };
            Assert.IsTrue((await controller.SaveAsync(request)).Successful);
            Assert.IsNull(item.LastSyncDate);
            Assert.IsNull(item.LastCheckedDate);
            Assert.IsNull(item.LiveRecordCount);
            Assert.IsNull(item.DevRecordCount);
            Assert.AreEqual("Friendly name",item.DisplayName);
            item.LastSyncDate = date;
            request.ResetLastSyncDate=true;
            Assert.IsTrue((await controller.SaveAsync(request)).Successful);
            Assert.IsNull(item.LastSyncDate);
            store.Verify(x => x.UpdateAsync(item, It.IsAny<CancellationToken>()), Times.Exactly(3));
            Assert.IsFalse((await controller.ReadAsync("DevOpsCredential")).Successful);
            Assert.IsFalse((await controller.ReadAsync("entity-base:AgentContext")).Successful);
            env.SetupGet(x => x.EnvironmentName).Returns("Production");
            Assert.IsFalse((await controller.ReadAsync(item.CollectionName)).Successful);
            Assert.IsFalse((await controller.SaveAsync(request)).Successful);
        }
    }
}
