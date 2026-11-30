using System.Reflection;
using AnalyticsService.Services;
using EnrollmentService.Services;
using ExamAttemptService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.HostComposition.Workers;
using ExamSolution.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NotificationService.Services;
using ProctoringService.Services;
using QuestionBankService.Services;
using ResultService.Services;
using WalletService.Services;

namespace ArchitectureTests;

public class Phase7WorkerArchitectureTests
{
    private static readonly string[] ModuleAssemblyNames =
    {
        "AuthService",
        "ExamService",
        "QuestionBankService",
        "ExamAttemptService",
        "ResultService",
        "ProctoringService",
        "WalletService",
        "EnrollmentService",
        "CourseService",
        "VideoClassesService",
        "StorageService",
        "NotificationService",
        "AnalyticsService"
    };

    [Fact]
    public void WorkerAndHostComposition_TargetNet9_AndModulesStayIsolatedFromHosts()
    {
        var compositionAsm = typeof(ExamPlatform.HostComposition.HostModuleRegistrationExtensions).Assembly;
        var workerAsm = typeof(WorkerHostFactory).Assembly;

        foreach (var hostAsm in new[] { compositionAsm, workerAsm })
        {
            var tf = hostAsm.GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>()?.FrameworkName;
            Assert.Equal(".NETCoreApp,Version=v9.0", tf);
        }

        // Composition layer references Persistence & Abstractions and all 13 modules; Worker references Observability
        var compRefs = compositionAsm.GetReferencedAssemblies().Select(a => a.Name!).ToHashSet(StringComparer.Ordinal);
        var workerRefs = workerAsm.GetReferencedAssemblies().Select(a => a.Name!).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("BuildingBlocks.Abstractions", compRefs);
        Assert.Contains("BuildingBlocks.Persistence", compRefs);
        Assert.Contains("BuildingBlocks.Observability", workerRefs);
        Assert.Contains("ExamPlatform.HostComposition", workerRefs);
        foreach (var moduleName in ModuleAssemblyNames)
        {
            Assert.Contains(moduleName, compRefs);
        }

        // Modules must NEVER reverse-depend on HostComposition or Worker
        foreach (var moduleName in ModuleAssemblyNames)
        {
            var moduleAsm = Assembly.Load(moduleName);
            var moduleRefs = moduleAsm.GetReferencedAssemblies().Select(a => a.Name!).ToHashSet(StringComparer.Ordinal);
            Assert.DoesNotContain("ExamPlatform.HostComposition", moduleRefs);
            Assert.DoesNotContain("ExamSolution.Worker", moduleRefs);
        }
    }

    [Fact]
    public void WorkerHostFactory_RegistersWorkersAndResolvesAllModuleServices()
    {
        var builder = WorkerHostFactory.CreateBuilder(new[] { "--environment", "Development" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MongoDb:ConnectionString"] = "mongodb://localhost:27017",
            ["Jwt:Key"] = "Phase7WorkerStrongKey_9481A7C2D5E0F3B8_2026_Validated",
            ["Email:Provider"] = "Log"
        });

        using var host = builder.Build();
        var hostedServices = host.Services.GetServices<IHostedService>().Select(s => s.GetType()).ToList();

        Assert.Contains(typeof(OutboxProcessorWorker), hostedServices);
        Assert.Contains(typeof(AttemptExpirationWorker), hostedServices);
        Assert.Contains(typeof(BackgroundJobWorker), hostedServices);

        Assert.NotNull(host.Services.GetRequiredService<IPlatformCache>());
        Assert.NotNull(host.Services.GetRequiredService<IOutboxWakeupSignal>());
        Assert.NotNull(host.Services.GetRequiredService<IBackgroundJobQueue>());

        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;
        Assert.NotNull(sp.GetRequiredService<ITokenSecurityValidator>());
        Assert.NotNull(sp.GetRequiredService<AttemptManagementService>());
        Assert.NotNull(sp.GetRequiredService<NotificationManagementService>());
        Assert.NotNull(sp.GetRequiredService<EvaluationService>());
        Assert.NotNull(sp.GetRequiredService<QuestionService>());
        Assert.NotNull(sp.GetRequiredService<ProctoringManagementService>());
        Assert.NotNull(sp.GetRequiredService<AnalyticsManagementService>());
        Assert.NotNull(sp.GetRequiredService<EnrollmentManager>());
        Assert.NotNull(sp.GetRequiredService<WalletManager>());
    }
}
