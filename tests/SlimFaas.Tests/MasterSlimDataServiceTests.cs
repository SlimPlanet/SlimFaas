using DotNext.Net.Cluster.Consensus.Raft;
using Moq;
using SlimData;
using SlimFaas;
using Xunit;

namespace SlimFaas.Tests;

public sealed class MasterSlimDataServiceTests
{
    [Fact]
    public void IsMaster_requires_leadership_consensus_and_an_active_lease()
    {
        var cluster = new Mock<IRaftCluster>(MockBehavior.Strict);
        var leaseToken = CancellationToken.None;
        var leadershipToken = CancellationToken.None;
        var ticket = new LeadershipTicket(1, 2);
        cluster.Setup(x => x.GetLeadershipTicket(out leadershipToken)).Returns(ticket);
        cluster.SetupGet(x => x.ConsensusToken).Returns(CancellationToken.None);
        cluster.Setup(x => x.TryGetLeaseToken(ticket, out leaseToken)).Returns(true);
        var protocol = CompatibleProtocol();

        var service = new MasterSlimDataService(cluster.Object, protocol.Object);

        Assert.True(service.IsMaster);
    }

    [Fact]
    public void IsMaster_is_false_for_a_follower_without_a_leadership_ticket()
    {
        var cluster = new Mock<IRaftCluster>(MockBehavior.Strict);
        var leadershipToken = new CancellationToken(canceled: true);
        cluster.Setup(x => x.GetLeadershipTicket(out leadershipToken)).Returns((LeadershipTicket?)null);
        var service = new MasterSlimDataService(cluster.Object, CompatibleProtocol().Object);

        Assert.False(service.IsMaster);
        cluster.Verify(x => x.GetLeadershipTicket(out leadershipToken), Times.Once);
        cluster.VerifyNoOtherCalls();
    }

    [Fact]
    public void IsMaster_is_false_without_consensus()
    {
        var cluster = new Mock<IRaftCluster>(MockBehavior.Strict);
        var leadershipToken = CancellationToken.None;
        var ticket = new LeadershipTicket(1, 2);
        cluster.Setup(x => x.GetLeadershipTicket(out leadershipToken)).Returns(ticket);
        cluster.SetupGet(x => x.ConsensusToken).Returns(new CancellationToken(canceled: true));
        var protocol = CompatibleProtocol();

        var service = new MasterSlimDataService(cluster.Object, protocol.Object);

        Assert.False(service.IsMaster);
    }

    [Fact]
    public void IsMaster_is_false_without_an_active_lease()
    {
        var cluster = new Mock<IRaftCluster>(MockBehavior.Strict);
        var leaseToken = new CancellationToken(canceled: true);
        var leadershipToken = CancellationToken.None;
        var ticket = new LeadershipTicket(1, 2);
        cluster.Setup(x => x.GetLeadershipTicket(out leadershipToken)).Returns(ticket);
        cluster.SetupGet(x => x.ConsensusToken).Returns(CancellationToken.None);
        cluster.Setup(x => x.TryGetLeaseToken(ticket, out leaseToken)).Returns(true);
        var protocol = CompatibleProtocol();

        var service = new MasterSlimDataService(cluster.Object, protocol.Object);

        Assert.False(service.IsMaster);
    }

    [Fact]
    public void IsMaster_is_false_when_the_command_protocol_is_incompatible()
    {
        var cluster = new Mock<IRaftCluster>(MockBehavior.Strict);
        var protocol = new Mock<ISlimDataProtocolCompatibility>(MockBehavior.Strict);
        protocol.SetupGet(x => x.IsCompatible).Returns(false);

        var service = new MasterSlimDataService(cluster.Object, protocol.Object);

        Assert.False(service.IsMaster);
    }

    private static Mock<ISlimDataProtocolCompatibility> CompatibleProtocol()
    {
        var protocol = new Mock<ISlimDataProtocolCompatibility>(MockBehavior.Strict);
        protocol.SetupGet(x => x.IsCompatible).Returns(true);
        return protocol;
    }
}
