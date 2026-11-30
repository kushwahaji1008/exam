using ExamPlatform.BuildingBlocks.Observability;
using ExamPlatform.HostComposition;
using ExamSolution.Worker;

var host = WorkerHostFactory.CreateBuilder(args).Build();
await host.RunAsync();

namespace ExamSolution.Worker
{
    public static class WorkerHostFactory
    {
        public static HostApplicationBuilder CreateBuilder(string[]? args = null)
        {
            var builder = Host.CreateApplicationBuilder(args ?? Array.Empty<string>());

            builder.Services.AddExamPlatformBuildingBlocks(builder.Configuration, builder.Environment);
            builder.Services.AddSignalR();
            builder.Services.AddHttpClient();
            builder.Services.AddExamPlatformModules();
            builder.Services.AddExamPlatformBackgroundWorkers();

            return builder;
        }
    }
}
