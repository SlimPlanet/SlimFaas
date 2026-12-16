using Moq;
using SlimFaas.Kubernetes;

namespace SlimFaas.Tests.Scaling;

public sealed class AdmissionScalingTests
{
    private static readonly AdmissionPolicy Policy = new() { Sync = new(AdmissionMode.Local) };

    [Fact]
    public async Task Service_routing_only_excludes_the_incompatible_function_on_every_refresh()
    {
        var fixture = new ScalingTestFixture();
        fixture.Options.Value.BaseFunctionUrl = "http://{function}:80";
        var invalid = new DeploymentInformation("B", "default", [], new(), 1, Admission: Policy);
        foreach (string ip in new[] { "10.0.0.1", "10.0.0.2" })
        {
            var pod = new PodInformation("a", true, true, ip, "A", [80]);
            await fixture.SetFunctions(functions: [invalid, new("A", "default", [pod], new(), 1)]);
            var found = Assert.Single(fixture.Replicas.Deployments.Functions);
            Assert.Equal("A", found.Deployment);
            Assert.Equal(ip, Assert.Single(found.Pods).Ip);
        }
    }

    [Fact]
    public async Task Accepted_http_only_scale_up_consumes_the_period_budget()
    {
        var fixture = new ScalingTestFixture();
        var config = new ScaleConfig
        {
            ReplicaMax = 20, Behavior = new() { ScaleUp = new() { Policies = [new(ScalePolicyType.Pods, 1, 60)] } }
        };
        await fixture.SetFunctions(functions: [new(fixture.Name, "default", [], new(), 1, Admission: Policy, Scale: config)]);
        for (int i = 0; i < 80; i++) fixture.Admission.Load(fixture.Name).StartDefault();
        for (int i = 0; i < 2; i++)
        {
            fixture.Time.Now = DateTimeOffset.FromUnixTimeSeconds(1000 + i);
            await fixture.Replicas.CheckScaleAsync("default");
            Assert.Equal(2, fixture.Replicas.Deployments.Functions[0].Replicas);
        }
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.IsAny<ReplicaRequest>()), Times.Once);
    }
}
