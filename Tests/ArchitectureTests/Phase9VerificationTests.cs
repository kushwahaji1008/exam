using System.Text.RegularExpressions;

namespace ArchitectureTests;

public class Phase9VerificationTests
{
    private static string ResolveBackendRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "ExamPlatform.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }

    [Fact]
    public void Phase9_LoadTests_And_ChaosScripts_Exist_ReferenceRealRoutes_AndEnforceSlas()
    {
        var root = ResolveBackendRoot();

        string[] requiredFiles =
        {
            "Tests/LoadTests/README.md",
            "Tests/LoadTests/PRODUCTION_READINESS_SIGNOFF_TEMPLATE.md",
            "Tests/LoadTests/run-phase9-suite.sh",
            "Tests/LoadTests/lib/exam-client.js",
            "Tests/LoadTests/lib/signalr-ws.js",
            "Tests/LoadTests/scenarios/full-exam-5k.js",
            "Tests/LoadTests/scenarios/signalr-hubs-5k.js",
            "Tests/LoadTests/chaos/chaos-exam-5k.js",
            "Tests/LoadTests/chaos/chaos-kill-api.sh",
            "Tests/LoadTests/chaos/chaos-drop-redis.sh",
            "Tests/LoadTests/chaos/chaos-mongo-stepdown.sh",
            "Tests/LoadTests/scripts/seed-loadtest.cjs",
            "docker/docker-compose.k6.yml"
        };

        foreach (var rel in requiredFiles)
        {
            var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(full), $"Expected Phase 9 file missing: {rel}");
        }

        var fullRamp = File.ReadAllText(Path.Combine(root, "Tests", "LoadTests", "scenarios", "full-exam-5k.js"));
        var examClient = File.ReadAllText(Path.Combine(root, "Tests", "LoadTests", "lib", "exam-client.js"));
        var signalrWs = File.ReadAllText(Path.Combine(root, "Tests", "LoadTests", "lib", "signalr-ws.js"));
        var chaosKill = File.ReadAllText(Path.Combine(root, "Tests", "LoadTests", "chaos", "chaos-kill-api.sh"));
        var chaosRedis = File.ReadAllText(Path.Combine(root, "Tests", "LoadTests", "chaos", "chaos-drop-redis.sh"));
        var chaosMongo = File.ReadAllText(Path.Combine(root, "Tests", "LoadTests", "chaos", "chaos-mongo-stepdown.sh"));

        // Verify 1,000 -> 3,000 -> 5,000 ramp targets
        Assert.Contains("target: 1000", fullRamp);
        Assert.Contains("target: 3000", fullRamp);
        Assert.Contains("target: 5000", fullRamp);

        // Verify mandatory Phase 9 SLAs & zero-loss / zero-5xx thresholds
        Assert.Contains("autosave_ms: ['p(95)<80'", fullRamp);
        Assert.Contains("exam_start_ms: ['p(95)<300']", fullRamp);
        Assert.Contains("submit_ms: ['p(95)<150']", fullRamp);
        Assert.Contains("unhandled_5xx: ['count==0']", fullRamp);
        Assert.Contains("lost_answers: ['count==0']", fullRamp);
        Assert.Contains("duplicate_submissions: ['count==0']", fullRamp);

        // Verify scripts target actual API endpoints (not phantom routes)
        Assert.Contains("/api/v1/auth/login", examClient);
        Assert.Contains("/api/v1/auth/refresh-token", examClient);
        Assert.Contains("/api/v1/attempts", examClient);
        Assert.Contains("/responses/", examClient);
        Assert.Contains("/submit", examClient);
        Assert.Contains("/negotiate?negotiateVersion=1", signalrWs);
        Assert.Contains("/hubs/notifications", fullRamp);
        Assert.Contains("/hubs/proctoring", fullRamp);

        // Verify chaos drills cover kill API, drop Redis, and Mongo stepDown
        Assert.Contains("kill api-1", chaosKill);
        Assert.Contains("pause redis", chaosRedis);
        Assert.Contains("rs.stepDown(", chaosMongo);

        // Verify balanced braces in all k6 scripts
        foreach (var jsPath in Directory.GetFiles(Path.Combine(root, "Tests", "LoadTests"), "*.js", SearchOption.AllDirectories))
        {
            var src = File.ReadAllText(jsPath);
            int openCurly = src.Count(c => c == '{');
            int closeCurly = src.Count(c => c == '}');
            Assert.True(openCurly == closeCurly && openCurly > 0, $"Unbalanced braces in {jsPath}");
            Assert.False(Regex.IsMatch(src, @"emailOrUsername"), $"Invalid field name emailOrUsername found in {jsPath}");
        }
    }
}
