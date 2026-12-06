using ExamPlatform.BuildingBlocks.Observability;
using ExamPlatform.HostComposition;

namespace ExamSolution.Worker
{
    public static class WorkerProgram
    {
        public static async Task Main(string[] args)
        {
            var host = WorkerHostFactory.CreateBuilder(args).Build();
            await host.RunAsync();
        }
    }

    public static class WorkerHostFactory
    {
        public static HostApplicationBuilder CreateBuilder(string[]? args = null)
        {
            var builder = Host.CreateApplicationBuilder(args ?? Array.Empty<string>());

            builder.Services.AddExamPlatformBuildingBlocks(builder.Configuration, builder.Environment);
            builder.Services.AddExamPlatformSerilog(builder.Configuration, builder.Environment, "ExamSolution.Worker");
            builder.Services.AddExamPlatformOpenTelemetry(builder.Configuration, "ExamSolution.Worker", exposeAspNetCorePrometheusEndpoint: false);
            builder.Services.AddHostedService<WorkerObservabilityServer>();
            builder.Services.AddSignalR();
            builder.Services.AddHttpClient();
            builder.Services.AddExamPlatformModules();
            builder.Services.AddExamPlatformBackgroundWorkers();

            return builder;
        }
    }
}
