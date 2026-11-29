using System.Reflection;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Messaging;
using ExamPlatform.BuildingBlocks.Persistence;

namespace ExamPlatform.ArchitectureTests;

public class ModularArchitectureTests
{
    [Fact]
    public void BuildingBlocks_Common_MustNotDependOnInfrastructureOrAspNetCore()
    {
        var refs = typeof(AggregateRoot<>).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.DoesNotContain(refs, r => r.StartsWith("MongoDB", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(refs, r => r.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(refs, r => r.StartsWith("Microsoft.Extensions.Hosting", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BuildingBlocks_Abstractions_MustNotDependOnInfrastructureOrAspNetCore()
    {
        var refs = typeof(ICqrsDispatcher).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.DoesNotContain(refs, r => r.StartsWith("MongoDB", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(refs, r => r.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(refs, r => r == "BuildingBlocks.Common");
    }

    [Fact]
    public void BuildingBlocks_Messaging_MustNotDependOnMongoOrAspNetCore()
    {
        var refs = typeof(NativeCqrsDispatcher).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.DoesNotContain(refs, r => r.StartsWith("MongoDB", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(refs, r => r.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BuildingBlocks_Persistence_MustNotDependOnAspNetCore()
    {
        var refs = typeof(MongoClientFactory).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.DoesNotContain(refs, r => r.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void HostProgram_MustTargetNet9AndWireBuildingBlocks()
    {
        var hostAssembly = typeof(Program).Assembly;
        var tfm = hostAssembly.GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>()?.FrameworkName;
        Assert.Equal(".NETCoreApp,Version=v9.0", tfm);

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<Assembly>();
        queue.Enqueue(hostAssembly);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var r in current.GetReferencedAssemblies())
            {
                if (r.Name is null || !visited.Add(r.Name)) continue;
                if (r.Name.StartsWith("BuildingBlocks.", StringComparison.OrdinalIgnoreCase))
                    queue.Enqueue(Assembly.Load(r));
            }
        }

        Assert.Contains("BuildingBlocks.Common", visited);
        Assert.Contains("BuildingBlocks.Abstractions", visited);
        Assert.Contains("BuildingBlocks.Security", visited);
        Assert.Contains("BuildingBlocks.Persistence", visited);
        Assert.Contains("BuildingBlocks.Messaging", visited);
        Assert.Contains("BuildingBlocks.Observability", visited);
    }

    [Fact]
    public void ModuleAssemblies_MustNotIntroduceNewCrossModuleCompileDependencies()
    {
        // Baseline: only EnrollmentService temporarily references CourseService & WalletService until Phase 5 removes it.
        var moduleNames = new[]
        {
            "AuthService", "ExamService", "QuestionBankService", "ExamAttemptService",
            "ResultService", "ProctoringService", "WalletService", "EnrollmentService",
            "CourseService", "VideoClassesService", "StorageService", "NotificationService",
            "AnalyticsService"
        };

        var moduleSet = moduleNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hostRefs = typeof(Program).Assembly.GetReferencedAssemblies();

        foreach (var moduleName in moduleNames)
        {
            var refName = hostRefs.FirstOrDefault(r => string.Equals(r.Name, moduleName, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(refName);
            var asm = Assembly.Load(refName!);
            var peerRefs = asm.GetReferencedAssemblies()
                .Select(a => a.Name!)
                .Where(n => moduleSet.Contains(n))
                .OrderBy(n => n)
                .ToArray();

            if (string.Equals(moduleName, "EnrollmentService", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal(new[] { "CourseService", "WalletService" }, peerRefs);
            }
            else
            {
                Assert.Empty(peerRefs);
            }
        }
    }
}
