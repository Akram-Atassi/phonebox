using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using PhoneBox.Agent;
using Xunit;

public sealed class BatteryDeviceIdsTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("phonebox-battery-");
    private string KeyPath => Path.Combine(_directory.FullName, BatteryDeviceIds.FileName);
    private BatteryDeviceIds Start() => new(_directory.FullName);
    private static readonly DeviceBattery Mouse = new DeviceBattery("Mouse", 67, "mouse", false)
        .IdentifiedBy("bluetooth", "0123456789AB");

    public void Dispose() => _directory.Delete(recursive: true);

    [Fact]
    public void PanelReceivesOnlyTheKeyedIdAndItSurvivesRestart()
    {
        var first = Start().ForPanel(Mouse);
        var key = File.ReadAllBytes(KeyPath);
        Assert.Equal(32, key.Length);
        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("bluetooth:0123456789AB"));
        Assert.Equal(Convert.ToHexStringLower(expected)[..32], first.Id);
        var restarted = Start();
        Assert.Equal(first.Id, restarted.ForPanel(Mouse with { Name = "Renamed", Level = 21 }).Id);
        Assert.NotEqual(first.Id, restarted.ForPanel(Mouse.IdentifiedBy("hidraw", "0123456789AB")).Id);
        Assert.NotEqual(first.Id, restarted.ForPanel(Mouse.IdentifiedBy("bluetooth", "0123456789AC")).Id);

        var json = JsonSerializer.Serialize(first, JsonSerializerOptions.Web);
        Assert.Contains($"\"id\":\"{first.Id}\"", json);
        Assert.DoesNotContain("0123456789AB", json);
        Assert.DoesNotContain("0123456789AB", JsonSerializer.Serialize(Mouse));
        Assert.DoesNotContain("0123456789AB", Mouse.ToString());

        var other = _directory.CreateSubdirectory("other");
        Assert.NotEqual(first.Id, new BatteryDeviceIds(other.FullName).ForPanel(Mouse).Id);
    }

    [Fact]
    public void NewKeyIsPrivateAndSharedByConcurrentStarts()
    {
        var ids = Enumerable.Range(0, 8).AsParallel().Select(_ => Start().ForPanel(Mouse).Id).ToArray();
        Assert.NotNull(ids[0]);
        Assert.All(ids, id => Assert.Equal(ids[0], id));
        var file = Assert.Single(_directory.GetFiles());
        Assert.Equal(KeyPath, file.FullName);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(KeyPath));
            return;
        }

        using var user = WindowsIdentity.GetCurrent();
        var acl = file.GetAccessControl();
        Assert.True(acl.AreAccessRulesProtected);
        Assert.Equal(user.User, acl.GetOwner(typeof(SecurityIdentifier)));
        var rule = Assert.Single(acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>());
        Assert.Equal(user.User, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
    }

    [Fact]
    public void AnonymousDevicesDoNotCreateAKeyAndDamagedKeysDoNotProduceIds()
    {
        Assert.Null(Start().ForPanel(new("Mouse", 67, "mouse", false)).Id);
        Assert.False(File.Exists(KeyPath));
        using (var file = AppPaths.CreateNewPrivate(KeyPath)) file.WriteByte(1);
        var reading = Start().ForPanel(Mouse);
        Assert.Null(reading.Id);
        Assert.Equal(67, reading.Level);
        Assert.Equal(1, new FileInfo(KeyPath).Length);
    }

    [Fact]
    public void AKeyReadableByOtherUsersIsRejected()
    {
        Assert.NotNull(Start().ForPanel(Mouse).Id);
        if (OperatingSystem.IsWindows())
        {
            var file = new FileInfo(KeyPath);
            var acl = file.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Read, AccessControlType.Allow));
            file.SetAccessControl(acl);
        }
        else File.SetUnixFileMode(KeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        Assert.Null(Start().ForPanel(Mouse).Id);
    }
}
