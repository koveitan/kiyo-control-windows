using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Kiyo.Windows;

namespace Kiyo.Windows.Tests;

public class AssistantPipeTests
{
    private readonly string _name = "KiyoControl.Tests." + Guid.NewGuid().ToString("N");

    private AssistantPipeServer Echo() => new(request => Task.FromResult<byte[]>([.. request, (byte)'!']), _name);

    [Fact]
    public void RoundTripSeveralTimes()
    {
        using var server = Echo();
        var big = Enumerable.Repeat((byte)65, 300_000).ToArray();
        for (var i = 0; i < 3; i++)
        {
            var reply = AssistantPipe.Send(big, _name);
            Assert.Equal(big.Length + 1, reply.Length);
            Assert.Equal((byte)'!', reply[^1]);
        }
    }

    [Fact]
    public async Task ServesClientsAtTheSameTime()
    {
        using var server = Echo();
        var replies = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(() => AssistantPipe.Send([(byte)i], _name))));
        Assert.Equal([0, 1, 2, 3], replies.Select(r => (int)r[0]).Order());
    }

    [Fact]
    public void NobodyListening() => Assert.ThrowsAny<Exception>(() => AssistantPipe.Send([1], _name));

    [Fact]
    public void StopsWhenDisposedAndCanStartAgainRightAway()
    {
        for (var i = 0; i < 3; i++)
        {
            using (Echo()) Assert.Equal(2, AssistantPipe.Send([1], _name).Length);
            Assert.ThrowsAny<Exception>(() => AssistantPipe.Send([1], _name));
        }
    }

    [Fact]
    public void RefusesANameThatIsAlreadyInUse()
    {
        using var other = new NamedPipeServerStream(_name, PipeDirection.InOut, 5);
        var e = Record.Exception(() => Echo().Dispose());
        Assert.True(e is IOException or UnauthorizedAccessException, $"{e}");
    }

    [Fact]
    public void OnlyThisUserAndNeverOverTheNetwork()
    {
        using var server = Echo();
        using var client = new NamedPipeClientStream(".", _name, PipeAccessRights.ReadPermissions | PipeAccessRights.ReadWrite,
            PipeOptions.None, TokenImpersonationLevel.None, HandleInheritability.None);
        client.Connect(1000);
        var rules = client.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        var allowed = Assert.Single(rules, r => r.AccessControlType == AccessControlType.Allow);
        Assert.Equal(WindowsIdentity.GetCurrent().User, allowed.IdentityReference);
        Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Deny &&
            ((SecurityIdentifier)r.IdentityReference).IsWellKnown(WellKnownSidType.NetworkSid));
    }
}
