using Unhost.Application;
using Unhost.Application.Models.DTO.Request;
using Unhost.Docker.Models;

namespace Unhost.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class ApplicationSettingsTests
{
    [Fact]
    public void NormalizeAndValidateEnv_AcceptsValidEntriesAndAllowsEqualsOrEmptyValues()
    {
        var entries = ApplicationSettings.NormalizeAndValidateEnv(
        [
            new EnvironmentVariableInput("LOG_LEVEL", "info"),
            new EnvironmentVariableInput("CONN_STR", "Host=db;Port=5432"),
            new EnvironmentVariableInput("EMPTY_OK", ""),
            new EnvironmentVariableInput("_UNDERSCORE_1", null)
        ]);

        Assert.Equal(
            ["LOG_LEVEL=info", "CONN_STR=Host=db;Port=5432", "EMPTY_OK=", "_UNDERSCORE_1="],
            entries);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1BAD")]
    [InlineData("BAD-NAME")]
    [InlineData("BAD=NAME")]
    [InlineData("BAD NAME")]
    public void NormalizeAndValidateEnv_RejectsInvalidKeys(string key)
    {
        var error = Assert.Throws<ApplicationProblem>(() =>
            ApplicationSettings.NormalizeAndValidateEnv([new EnvironmentVariableInput(key, "value")]));
        Assert.Equal(400, error.StatusCode);
    }

    [Fact]
    public void NormalizeAndValidateEnv_RejectsDuplicatesAndNulBytes()
    {
        var duplicate = Assert.Throws<ApplicationProblem>(() =>
            ApplicationSettings.NormalizeAndValidateEnv(
            [
                new EnvironmentVariableInput("A", "1"),
                new EnvironmentVariableInput("A", "2")
            ]));
        Assert.Equal(400, duplicate.StatusCode);

        var nul = Assert.Throws<ApplicationProblem>(() =>
            ApplicationSettings.NormalizeAndValidateEnv([new EnvironmentVariableInput("A", "bad\0value")]));
        Assert.Equal(400, nul.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../escape")]
    [InlineData("dir/file")]
    [InlineData(@"dir\file")]
    [InlineData(".hidden")]
    [InlineData("a..b")]
    [InlineData("has space")]
    public void ValidateSecretName_RejectsUnsafeNames(string name)
    {
        var error = Assert.Throws<ApplicationProblem>(() => ApplicationSettings.ValidateSecretName(name));
        Assert.Equal(400, error.StatusCode);
    }

    [Fact]
    public void ValidateSecretValue_EnforcesPresenceAndSwarm500KiBLimit()
    {
        var empty = Assert.Throws<ApplicationProblem>(() => ApplicationSettings.ValidateSecretValue(""));
        Assert.Equal(400, empty.StatusCode);

        var maxOk = new string('a', ApplicationSettings.MaxSecretBytes - 1);
        Assert.Equal(ApplicationSettings.MaxSecretBytes - 1, ApplicationSettings.ValidateSecretValue(maxOk).Length);

        var atLimit = new string('a', ApplicationSettings.MaxSecretBytes);
        var error = Assert.Throws<ApplicationProblem>(() => ApplicationSettings.ValidateSecretValue(atLimit));
        Assert.Equal(413, error.StatusCode);
    }

    [Fact]
    public void ValidateInitialSecrets_RejectsDuplicateNamesAndTargets()
    {
        var dupName = Assert.Throws<ApplicationProblem>(() =>
            ApplicationSettings.ValidateInitialSecrets(
            [
                new InitialSecretInput("db_pass", "one", "a"),
                new InitialSecretInput("db_pass", "two", "b")
            ]));
        Assert.Equal(400, dupName.StatusCode);

        var dupTarget = Assert.Throws<ApplicationProblem>(() =>
            ApplicationSettings.ValidateInitialSecrets(
            [
                new InitialSecretInput("db_pass", "one", "shared"),
                new InitialSecretInput("api_key", "two", "shared")
            ]));
        Assert.Equal(400, dupTarget.StatusCode);
    }

    [Fact]
    public void BuildDockerSecretName_StaysWithinDocker64CharLimitAndMatchesFormat()
    {
        var intentId = Guid.NewGuid().ToString("N");
        var maxLogicalName = new string('x', 64);

        var generated = ApplicationSettings.BuildDockerSecretName(intentId, maxLogicalName, 12345);

        Assert.True(generated.Length <= 64, $"Docker secret name length was {generated.Length}: {generated}");
        Assert.Matches($@"^uh-{intentId[..12]}-[0-9a-f]{{8}}-v12345-[0-9a-f]{{8}}$", generated);
    }

    [Fact]
    public void SecretBearingDtos_DoNotLeakValuesInToString()
    {
        const string secret = "super-sensitive-app-secret-value";
        var initial = new InitialSecretInput("db_password", secret, "db_password");
        var deploy = new CreateServiceRequest { Name = "app", Image = "nginx:stable", Secrets = [initial] };
        var create = new CreateApplicationSecretRequest("db_password", secret, "db_password");
        var rotate = new RotateApplicationSecretRequest(secret);
        var dockerCreate = new DockerSecretCreateRequest("uh-secret", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret)));
        var validated = new ApplicationSettings.ValidatedSecretInput("db_password", "db_password", System.Text.Encoding.UTF8.GetBytes(secret));

        Assert.DoesNotContain(secret, initial.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, deploy.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, create.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, rotate.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret)), dockerCreate.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, validated.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DescribeSettings_DistinguishesConvergedMidRolloutMixedAndScaledToZeroStates()
    {
        var secretV1 = new DockerSecret("sec-1", new(1), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            new("uh-v1", new Dictionary<string, string>
            {
                [ApplicationSettings.SecretNameLabel] = "db_password",
                [ApplicationSettings.SecretTargetLabel] = "db_password",
                [ApplicationSettings.SecretVersionLabel] = "1",
                [ApplicationSettings.SecretUpdatedAtLabel] = "1700000000000"
            }));
        var secretV2 = new DockerSecret("sec-2", new(2), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            new("uh-v2", new Dictionary<string, string>
            {
                [ApplicationSettings.SecretNameLabel] = "db_password",
                [ApplicationSettings.SecretTargetLabel] = "db_password",
                [ApplicationSettings.SecretVersionLabel] = "2",
                [ApplicationSettings.SecretUpdatedAtLabel] = "1700000005000"
            }));
        var map = new Dictionary<string, DockerSecret> { ["sec-1"] = secretV1, ["sec-2"] = secretV2 };

        var refV1 = ApplicationSettings.BuildSecretReference("sec-1", "uh-v1", "db_password");
        var refV2 = ApplicationSettings.BuildSecretReference("sec-2", "uh-v2", "db_password");
        var service = new DockerServiceListItem(
            "svc-1",
            new DockerServiceSpec
            {
                Name = "web",
                TaskTemplate = new DockerServiceTaskTemplate
                {
                    ContainerSpec = new DockerServiceContainerSpec
                    {
                        Image = "nginx@sha256:abc",
                        Env = ["MODE=v2"],
                        Secrets = [refV2]
                    }
                }
            },
            new(2),
            new(1, 1),
            null);

        // Mid-rollout: running task still has v1 while desired is v2.
        var oldTask = new DockerSwarmTask(
            "task-1", "svc-1", "running", new("running", "", ""), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            new DockerServiceTaskTemplate
            {
                ContainerSpec = new DockerServiceContainerSpec
                {
                    Image = "nginx@sha256:abc",
                    Env = ["MODE=v1"],
                    Secrets = [refV1]
                }
            });
        var midRollout = ApplicationSettings.DescribeSettings(service, [oldTask], map, 1);
        Assert.False(midRollout.InSync);
        Assert.True(midRollout.RunningTasksConsistent);
        Assert.Equal("v1", midRollout.ActiveEnvironmentVariables![0].Value);
        Assert.False(midRollout.Secrets[0].ActiveOnRunningTasks);
        Assert.Equal(1, midRollout.Secrets[0].ActiveVersion);
        Assert.Equal(2, midRollout.Secrets[0].Version);

        // Mixed running tasks during rolling update: newer task has new env/v2, older task still has old env/v1 + removed env/secret.
        var removedSecret = new DockerSecret("sec-old", new(1), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            new("uh-old", new Dictionary<string, string>
            {
                [ApplicationSettings.SecretNameLabel] = "legacy_key",
                [ApplicationSettings.SecretTargetLabel] = "legacy_key",
                [ApplicationSettings.SecretVersionLabel] = "1",
                [ApplicationSettings.SecretUpdatedAtLabel] = "1700000000000"
            }));
        map["sec-old"] = removedSecret;
        var refRemoved = ApplicationSettings.BuildSecretReference("sec-old", "uh-old", "legacy_key");

        var oldMixedTask = new DockerSwarmTask(
            "task-1", "svc-1", "running", new("running", "", ""), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            new DockerServiceTaskTemplate
            {
                ContainerSpec = new DockerServiceContainerSpec
                {
                    Image = "nginx@sha256:abc",
                    Env = ["MODE=v1", "REMOVED_KEY=still-active"],
                    Secrets = [refV1, refRemoved]
                }
            });
        var newTask = new DockerSwarmTask(
            "task-2", "svc-1", "running", new("running", "", ""), 2, DateTimeOffset.UtcNow.AddSeconds(1), DateTimeOffset.UtcNow.AddSeconds(1),
            service.Spec.TaskTemplate);
        var mixed = ApplicationSettings.DescribeSettings(service, [oldMixedTask, newTask], map, 2);
        Assert.False(mixed.InSync);
        Assert.False(mixed.RunningTasksConsistent);
        Assert.False(mixed.Secrets[0].ActiveOnRunningTasks);
        Assert.Null(mixed.Secrets[0].ActiveVersion);
        // Active collections must expose diverging value, all distinct running values, and removed env/secret still on older running task.
        Assert.Equal("v1", mixed.ActiveEnvironmentVariables!.Single(v => v.Name == "MODE").Value);
        Assert.Equal("still-active", mixed.ActiveEnvironmentVariables!.Single(v => v.Name == "REMOVED_KEY").Value);
        var mixedModeDesired = mixed.EnvironmentVariables.Single(v => v.Name == "MODE");
        Assert.Equal("mixed", mixedModeDesired.ActiveStatus);
        Assert.Contains("v1", mixedModeDesired.RunningValues!);
        Assert.Contains("v2", mixedModeDesired.RunningValues!);
        Assert.Contains(mixed.ActiveSecrets!, s => s.Name == "legacy_key" && !s.ActiveOnRunningTasks && s.ActiveVersion is null);
        Assert.Contains(mixed.ActiveSecrets!, s => s.SecretId == "sec-1" && !s.ActiveOnRunningTasks && s.ActiveVersion is null);
        Assert.Contains(mixed.ActiveSecrets!, s => s.SecretId == "sec-2" && !s.ActiveOnRunningTasks && s.ActiveVersion is null);

        // Secret-only mixed rollout: unchanged env var must stay Active even when RunningTasksConsistent is false.
        var secretOnlyOldTask = new DockerSwarmTask(
            "task-sec-old", "svc-1", "running", new("running", "", ""), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            new DockerServiceTaskTemplate
            {
                ContainerSpec = new DockerServiceContainerSpec
                {
                    Image = "nginx@sha256:abc",
                    Env = ["MODE=v2"],
                    Secrets = [refV1]
                }
            });
        var secretOnlyMixed = ApplicationSettings.DescribeSettings(service, [secretOnlyOldTask, newTask], map, 2);
        Assert.False(secretOnlyMixed.RunningTasksConsistent);
        Assert.Equal("active", secretOnlyMixed.EnvironmentVariables.Single(v => v.Name == "MODE").ActiveStatus);

        // Missing task spec must not falsely report convergence.
        var unknownSpecTask = new DockerSwarmTask(
            "task-unknown", "svc-1", "running", new("running", "", ""), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
        var unknownState = ApplicationSettings.DescribeSettings(service, [unknownSpecTask], map, 1);
        Assert.False(unknownState.InSync);
        Assert.False(unknownState.RunningTasksConsistent);
        Assert.False(unknownState.TaskSpecsComplete);
        Assert.Null(unknownState.ActiveEnvironmentVariables);
        Assert.Null(unknownState.ActiveSecrets);

        // Partially unavailable task specs (one task with spec, one omitting spec) must report TaskSpecsComplete = false
        // rather than implying mixed settings across known tasks.
        var partialUnknownState = ApplicationSettings.DescribeSettings(service, [newTask, unknownSpecTask], map, 2);
        Assert.False(partialUnknownState.InSync);
        Assert.False(partialUnknownState.RunningTasksConsistent);
        Assert.False(partialUnknownState.TaskSpecsComplete);
        Assert.NotNull(partialUnknownState.ActiveEnvironmentVariables);
        Assert.NotNull(partialUnknownState.ActiveSecrets);
        Assert.Equal("unknown", partialUnknownState.EnvironmentVariables.Single(v => v.Name == "MODE").ActiveStatus);
        Assert.False(partialUnknownState.Secrets[0].ActiveOnRunningTasks);
        Assert.Null(partialUnknownState.Secrets[0].ActiveVersion);

        // Complete task specs on converged and mixed states report TaskSpecsComplete = true.
        Assert.True(mixed.TaskSpecsComplete);
        Assert.True(midRollout.TaskSpecsComplete);

        // Empty File.Name falls back consistently across ResolveSecretMetadata and SecretRefsEqual.
        var emptyFileNameRef = new DockerSecretReference
        {
            SecretID = "sec-2",
            SecretName = "uh-v2",
            File = new DockerFileTarget { Name = "" }
        };
        Assert.True(ApplicationSettings.SecretRefsEqual([refV2], [emptyFileNameRef], map));

        // Different logical secret reusing the same target must not inherit another secret's ActiveVersion.
        var renamedSecret = new DockerSecret("sec-renamed", new(1), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            new("uh-renamed", new Dictionary<string, string>
            {
                [ApplicationSettings.SecretNameLabel] = "new_db_password",
                [ApplicationSettings.SecretTargetLabel] = "db_password",
                [ApplicationSettings.SecretVersionLabel] = "1"
            }));
        map["sec-renamed"] = renamedSecret;
        var renamedService = service with
        {
            Spec = service.Spec with
            {
                TaskTemplate = new DockerServiceTaskTemplate
                {
                    ContainerSpec = new DockerServiceContainerSpec
                    {
                        Image = "nginx@sha256:abc",
                        Secrets = [ApplicationSettings.BuildSecretReference("sec-renamed", "uh-renamed", "db_password")]
                    }
                }
            }
        };
        var renamedState = ApplicationSettings.DescribeSettings(renamedService, [oldTask], map, 1);
        Assert.Null(renamedState.Secrets[0].ActiveVersion);
        Assert.False(renamedState.Secrets[0].ActiveOnRunningTasks);

        // Same logical secret recreated at a different target must not inherit the old target's ActiveVersion.
        var retargetedSecret = new DockerSecret("sec-retargeted", new(1), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            new("uh-retargeted", new Dictionary<string, string>
            {
                [ApplicationSettings.SecretNameLabel] = "db_password",
                [ApplicationSettings.SecretTargetLabel] = "db_password_new",
                [ApplicationSettings.SecretVersionLabel] = "2"
            }));
        map["sec-retargeted"] = retargetedSecret;
        var retargetedService = service with
        {
            Spec = service.Spec with
            {
                TaskTemplate = new DockerServiceTaskTemplate
                {
                    ContainerSpec = new DockerServiceContainerSpec
                    {
                        Image = "nginx@sha256:abc",
                        Secrets = [ApplicationSettings.BuildSecretReference("sec-retargeted", "uh-retargeted", "db_password_new")]
                    }
                }
            }
        };
        var retargetedState = ApplicationSettings.DescribeSettings(retargetedService, [oldTask], map, 1);
        var retargetedDesired = Assert.Single(retargetedState.Secrets);
        Assert.Equal("db_password", retargetedDesired.Name);
        Assert.Equal("db_password_new", retargetedDesired.Target);
        Assert.Equal(2, retargetedDesired.Version);
        Assert.Null(retargetedDesired.ActiveVersion);
        Assert.False(retargetedDesired.ActiveOnRunningTasks);
        Assert.Contains(retargetedState.ActiveSecrets!, s => s.Name == "db_password" && s.Target == "db_password" && s.Version == 1);

        // External secret mounted at an absolute Linux path preserves its true mount path without /run/secrets/ prefix.
        var externalAbsRef = ApplicationSettings.BuildSecretReference("ext-abs-1", "nginx_site_conf", "/etc/nginx/site.conf");
        var externalAbsService = service with
        {
            Spec = service.Spec with
            {
                TaskTemplate = new DockerServiceTaskTemplate
                {
                    ContainerSpec = new DockerServiceContainerSpec
                    {
                        Image = "nginx@sha256:abc",
                        Secrets = [externalAbsRef]
                    }
                }
            }
        };
        var externalAbsTask = new DockerSwarmTask(
            "task-abs", "svc-1", "running", new("running", "", ""), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            externalAbsService.Spec.TaskTemplate);
        var externalAbsState = ApplicationSettings.DescribeSettings(externalAbsService, [externalAbsTask], map, 1);
        var externalAbsSecret = Assert.Single(externalAbsState.Secrets);
        Assert.False(externalAbsSecret.Managed);
        Assert.Equal("/etc/nginx/site.conf", externalAbsSecret.Target);
        Assert.Equal("/etc/nginx/site.conf", externalAbsSecret.MountPath);
        Assert.Equal("/etc/nginx/site.conf", Assert.Single(externalAbsState.ActiveSecrets!).MountPath);

        // Converged: all running tasks match desired.
        var converged = ApplicationSettings.DescribeSettings(service, [newTask], map, 1);
        Assert.True(converged.InSync);
        Assert.True(converged.RunningTasksConsistent);
        Assert.True(converged.Secrets[0].ActiveOnRunningTasks);
        Assert.Equal(2, converged.Secrets[0].ActiveVersion);

        // Scaled to zero: no running tasks, InSync is true when desiredReplicas == 0.
        var scaledZero = ApplicationSettings.DescribeSettings(service, [], map, 0);
        Assert.True(scaledZero.InSync);
        Assert.Null(scaledZero.ActiveEnvironmentVariables);
        Assert.Null(scaledZero.ActiveSecrets);
        Assert.False(scaledZero.Secrets[0].ActiveOnRunningTasks);

        // Legacy or externally edited duplicate env keys must not crash mixed-rollout inspection.
        var duplicateDesiredService = service with
        {
            Spec = service.Spec with
            {
                TaskTemplate = new DockerServiceTaskTemplate
                {
                    ContainerSpec = new DockerServiceContainerSpec
                    {
                        Image = "nginx@sha256:abc",
                        Env = ["MODE=first", "MODE=v2"]
                    }
                }
            }
        };
        var duplicateMixed = ApplicationSettings.DescribeSettings(duplicateDesiredService, [oldMixedTask, newTask], map, 2);
        Assert.False(duplicateMixed.InSync);
        Assert.Equal("v1", duplicateMixed.ActiveEnvironmentVariables!.Single(v => v.Name == "MODE").Value);

        // Live reference File.Name must take precedence over creation-time target label.
        var retargetedRef = ApplicationSettings.BuildSecretReference("sec-2", "uh-v2", "retargeted.key");
        var meta = ApplicationSettings.ResolveSecretMetadata(retargetedRef, map);
        Assert.Equal("db_password", meta.Name);
        Assert.Equal("retargeted.key", meta.Target);
        Assert.True(meta.Managed);
    }
}
