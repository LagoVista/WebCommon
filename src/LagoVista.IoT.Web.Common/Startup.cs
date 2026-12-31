using k8s;
using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Storage;
using LagoVista.Core.Interfaces;
using LagoVista.IoT.Logging.Loggers;
using LagoVista.IoT.Web.Common.Configuration;
using LagoVista.IoT.Web.Common.Interfaces;
using LagoVista.IoT.Web.Common.Interfaces.Services;
using LagoVista.IoT.Web.Common.Managers;
using LagoVista.IoT.Web.Common.Services;
using LagoVista.IoT.Web.Common.Utils;
using LagoVista.Relational.Storage;
using LagoVista.UserAdmin.Interfaces;
using LagoVista.Web.Common.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Resources;

[assembly: NeutralResourcesLanguage("en")]
namespace LagoVista.IoT.Web.Common
{
    public class Startup
    {
        public static void ConfigureServices(IServiceCollection services) => ConfigureServices(services, null);

        public static void ConfigureServices(IServiceCollection services, IConfiguration configuration)
        {
            services.AddTransient<IHostedServiceDiagnosticsManager, HostedServiceDiagnosticsManager>();
            services.AddTransient<IPlatformSmokeTestManager, PlatformSmokeTestManager>();
            services.AddTransient<IMetricsManager, Managers.MetricsManager>();
            services.AddTransient<IMetricsRepo, Repos.MetricsRepos>();
            services.AddTransient<ICacheAborter, CacheAborter>();
            services.AddSingleton<IRuntimeSignedRequestSessionService, RuntimeSignedRequestSessionService>();
            services.AddTransient<ISignedRequestHttpValidator, SignedRequestHttpValidator>();
            services.AddTransient<IEntryIntentService, EntryIntentService>();
            services.AddTransient<IMetricsBySessionRepo, Repos.MetricsBySessionRepo>();
            // Shared storage provider registration remains in WebCommon.
            services.AddTransient<IStorageRetentionPolicyStore, StorageRetentionPolicyStore>();
            services.AddScoped<Controllers.ICollectionReplicationProvider, Controllers.EntityBaseReplicationProvider>();
            services.AddTransient<Controllers.CollectionReplicationController>();
            global::LagoVista.JobRegistryExtensions.AddLagoVistaJob<Controllers.CollectionSyncJob>(services);
            global::LagoVista.JobRegistryExtensions.AddLagoVistaJob<Controllers.CollectionReconcileJob>(services);
            services.AddScoped<Controllers.ICollectionReplicationProvider, Controllers.ProducedArtifactReplicationProvider>();
            services.AddD3MDefinitions(D3MTypeRegistrationCatalog.Configure);
            services.AddPostgresMetricsStore();
            services.AddScoped<IPostgresAdminRepo, PostgresAdminRepo>();
            services.AddScoped<IQdrantAdminRepo, QdrantAdminRepo>();
            services.AddHttpClient("QdrantAdmin", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(15);
            });

            services.AddTransient<IMetricsLoggerSettings, MetricsLoggerSettings>();

            services.AddSingleton<IKubernetes>(_ =>
            {
                var config = KubernetesClientConfiguration.IsInCluster()
                    ? KubernetesClientConfiguration.InClusterConfig()
                    : KubernetesClientConfiguration.BuildConfigFromConfigFile();

                return new Kubernetes(config);
            });

            services.AddHttpClient("HostedServiceDiagnosticsCluster", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(5);
            });

            services.AddTransient<IKubernetesPodDiscoveryService, KubernetesPodDiscoveryService>();
            services.AddTransient<IHostedServiceClusterDiagnosticsService, HostedServiceClusterDiagnosticsService>();
            services.AddTransient<IHostedServiceDiagnosticsManager, HostedServiceDiagnosticsManager>();
            services.AddTransient<ILocalHostedServiceDiagnosticsService, LocalHostedServiceDiagnosticsService>();

            services.AddScoped<IProcessManager, LagoVista.Core.Managers.ProcessManager>();

            services.AddHttpClient("McpCapability", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
            });
            services.AddSingleton<IMcpCapabilityService, McpCapabilityService>();

            services.AddSingleton<IAppConfig, AppConfig>();

        }
    }
}

namespace LagoVista.DependencyInjection
{
    public static class WebCommonModule
    {
        public static void AddWebCommonModule(this IServiceCollection services, IConfigurationRoot configRoot, IAdminLogger logger)
        {
            LagoVista.IoT.Web.Common.Startup.ConfigureServices(services, configRoot);
        }
    }
}
