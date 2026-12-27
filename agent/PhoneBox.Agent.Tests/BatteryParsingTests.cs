using System.Text.Json;
using PhoneBox.Agent;
using Xunit;

public sealed class BatteryParsingTests
{
    [Fact]
    public void MacHidIdentityUsesTheSerialFromTheSameEntry()
    {
        var devices = BatteryMonitor.MacHidBatteries("""
            +-o Mouse
              "Product" = "Magic Mouse"
              "BatteryPercent" = 30
              "SerialNumber" = "first"
            +-o Mouse
              "SerialNumber" = "second"
              "BatteryPercent" = 40
              "Product" = "Magic Mouse"
            """).ToList();
        Assert.Equal([30, 40], devices.Select(d => d.Level));
        Assert.All(devices, d => Assert.NotNull(d.SourceKey));
        Assert.NotEqual(devices[0].SourceKey, devices[1].SourceKey);
    }

    [Theory]
    [InlineData("DeviceAddress", "01-23-45-67-89-ab")]
    [InlineData("SerialNumber", "0123456789AB")]
    [InlineData("SerialNumber", "01:23:45:67:89:AB")]
    public void MacGaugeKeepsItsIdentityWhenOnlyBluetoothAnswers(string field, string address)
    {
        var devices = BatteryMonitor.MacHidBatteries($"""
            +-o Mouse
              "Product" = "Magic Mouse"
              "BatteryPercent" = 30
              "{field}" = "{address}"
            """).ToList();
        using var doc = JsonDocument.Parse("""
            {"SPBluetoothDataType":[{"device_connected":[
              {"Renamed mouse":{"device_address":"01:23:45:67:89:AB","device_batteryLevelMain":"32%"}},
              {"Magic Mouse":{"device_address":"01:23:45:67:89:CD","device_batteryLevelMain":"80%"}}
            ]}]}
            """);
        var selected = Assert.Single(devices).SourceKey;
        Assert.NotNull(selected);
        BatteryMonitor.AddMacBluetoothBatteries(doc.RootElement, devices);
        Assert.Equal([30, 80], devices.Select(d => d.Level));
        Assert.NotEqual(devices[0].SourceKey, devices[1].SourceKey);

        devices.Clear();
        BatteryMonitor.AddMacBluetoothBatteries(doc.RootElement, devices);
        Assert.Equal(32, Assert.Single(devices, d => d.SourceKey == selected).Level);
    }

    [Fact]
    public void MacHidWithoutSerialUsesTheRegistryEntryRatherThanScanOrder()
    {
        const string first = """
            +-o Mouse <class AppleDevice, id 0x10000001, registered, matched>
              "Product" = "Mouse"
              "BatteryPercent" = 20
            """;
        const string second = """
            +-o Mouse <class AppleDevice, id 0x10000002, registered, matched>
              "Product" = "Mouse"
              "BatteryPercent" = 70
            """;
        var both = BatteryMonitor.MacHidBatteries(first + "\n" + second).ToList();
        Assert.All(both, d => Assert.NotNull(d.SourceKey));
        Assert.NotEqual(both[0].SourceKey, both[1].SourceKey);
        Assert.Equal(both[1].SourceKey, Assert.Single(BatteryMonitor.MacHidBatteries(second)).SourceKey);
    }

    [Fact]
    public void MacBluetoothKeepsSeparateDevicesOfTheSameModel()
    {
        using var doc = JsonDocument.Parse("""
            {"SPBluetoothDataType":[{"device_connected":[
              {"Buds":{"device_address":"AA:AA:AA:AA:AA:AA","device_batteryLevelMain":"35%"}},
              {"Buds":{"device_address":"BB:BB:BB:BB:BB:BB","device_batteryLevelMain":"80%"}}
            ]}]}
            """);
        var devices = new List<DeviceBattery>();
        BatteryMonitor.AddMacBluetoothBatteries(doc.RootElement, devices);
        Assert.Equal([35, 80], devices.Select(d => d.Level));
        Assert.NotEqual(devices[0].SourceKey, devices[1].SourceKey);
    }

    [Fact]
    public void MacBluetoothKeepsValidLevelsAndDevicesAroundMalformedEntries()
    {
        using var doc = JsonDocument.Parse("""
            {
              "SPBluetoothDataType": [
                {"device_connected": [
                  {"AirPods A":{"device_batteryLevelMain":"72%"}},
                  {"Unknown":{"device_batteryLevelMain":{}}},
                  {"AirPods B":{"device_batteryLevelLeft":false,"device_batteryLevelRight":"48%","device_batteryLevelMain":"60%"}},
                  null,
                  {"Malformed":0},
                  {"MX Keys":{"device_batteryLevelMain":"18%"}}
                ]},
                {"device_connected":null},
                {"device_connected":[{"Headset Z":{"device_batteryLevelMain":"25%"}}]}
              ]
            }
            """);
        var devices = new List<DeviceBattery> { new("MX Keys", 80, "keyboard", null) };

        BatteryMonitor.AddMacBluetoothBatteries(doc.RootElement, devices);

        Assert.Equal([
            new DeviceBattery("MX Keys", 80, "keyboard", null),
            new DeviceBattery("AirPods A", 72, "headphones", null),
            new DeviceBattery("AirPods B", 48, "headphones", null),
            new DeviceBattery("Headset Z", 25, "headphones", null)
        ], devices);
    }
}
