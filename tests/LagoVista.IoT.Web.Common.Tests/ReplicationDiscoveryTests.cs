using System.Linq;
using System.Threading.Tasks;
using LagoVista.IoT.Web.Common.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LagoVista.IoT.Web.Common.Tests
{
    [TestClass]
    public class ReplicationDiscoveryTests
    {
        [TestMethod]
        public async Task WebCommonMapsEndpointsWithoutJobManagerOrReplicationModule()
        {
            var assembly = typeof(CollectionReplicationController).Assembly;
            Assert.IsFalse(assembly.GetReferencedAssemblies().Any(reference =>
                reference.Name == "LagoVista.JobManager" || reference.Name == "LagoVista.Replication"));

            var builder = WebApplication.CreateBuilder();
            builder.Services.AddControllers().ConfigureApplicationPartManager(parts =>
                parts.ApplicationParts.Clear()).AddApplicationPart(assembly);
            await using var app = builder.Build();
            app.MapControllers();
            var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>().Select(endpoint => endpoint.RoutePattern.RawText).ToArray();
            CollectionAssert.Contains(routes, "api/sysadmin/collection-replication/manifests");
            CollectionAssert.Contains(routes, "api/collection-replication/export/{collection}");
        }
    }
}
