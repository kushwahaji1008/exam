namespace ArchitectureTests;

public class Phase8InfrastructureArchitectureTests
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
    public void Phase8_Containers_Compose_Monitoring_Scripts_And_Workflows_ExistAndAreHardened()
    {
        var root = ResolveBackendRoot();

        string[] requiredFiles =
        {
            "docker/api.Dockerfile",
            "docker/worker.Dockerfile",
            "docker/frontend.Dockerfile",
            "docker/docker-compose.yml",
            "docker/docker-compose.staging.yml",
            "docker/.env.example",
            "docker/nginx/nginx.conf",
            "docker/nginx/10-ensure-certs.sh",
            "docker/mongo-init/mongo-entrypoint.sh",
            "docker/mongo-init/init-rs.sh",
            "docker/monitoring/prometheus.yml",
            "docker/monitoring/alerts.yml",
            "docker/monitoring/grafana/provisioning/datasources/prometheus.yml",
            "docker/monitoring/grafana/provisioning/dashboards/dashboards.yml",
            "docker/monitoring/grafana/dashboards/examplatform-overview.json",
            "scripts/backup-mongo.sh",
            "scripts/restore-mongo.sh",
            "scripts/smoke-test.sh",
            "scripts/rolling-deploy.sh",
            "scripts/ROLLING_DEPLOY_AND_RESTORE_RUNBOOK.md",
            ".github/workflows/ci-cd.yml"
        };

        foreach (var rel in requiredFiles)
        {
            var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(full), $"Expected Phase 8 artifact missing: {rel}");
        }

        var apiDocker = File.ReadAllText(Path.Combine(root, "docker", "api.Dockerfile"));
        var workerDocker = File.ReadAllText(Path.Combine(root, "docker", "worker.Dockerfile"));
        var frontendDocker = File.ReadAllText(Path.Combine(root, "docker", "frontend.Dockerfile"));
        var compose = File.ReadAllText(Path.Combine(root, "docker", "docker-compose.yml"));
        var nginx = File.ReadAllText(Path.Combine(root, "docker", "nginx", "nginx.conf"));

        Assert.Contains("mcr.microsoft.com/dotnet/aspnet:9.0", apiDocker);
        Assert.Contains("USER $APP_UID", apiDocker);
        Assert.Contains("mcr.microsoft.com/dotnet/aspnet:9.0", workerDocker);
        Assert.Contains("USER $APP_UID", workerDocker);
        Assert.Contains("nginx:1.27-alpine", frontendDocker);
        Assert.Contains("USER nginx", frontendDocker);

        Assert.Contains("mongo:8.0", compose);
        Assert.Contains("redis:7-alpine", compose);
        Assert.Contains("nginx:1.27-alpine", compose);
        Assert.Contains("internal: true", compose);
        Assert.DoesNotContain("27017:27017", compose);
        Assert.DoesNotContain("6379:6379", compose);

        Assert.Contains("location /hubs/", nginx);
        Assert.Contains("proxy_set_header Upgrade $http_upgrade;", nginx);
        Assert.Contains("location /_internal_storage/", nginx);
        Assert.Contains("internal;", nginx);
        Assert.Contains("location = /metrics", nginx);
    }
}
