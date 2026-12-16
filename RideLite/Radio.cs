using System.IO;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;

namespace RideLite;

public record Peripheral(ulong Address, string Name)
{
    public override string ToString() => $"{Name} · {Address & 65535:X4}";
}

public sealed class Radio : IDisposable
{
    static Guid Uuid(int id) => Guid.Parse($"0000{id:x4}-0000-1000-8000-00805f9b34fb");
    static byte[] Bytes(IBuffer buffer)
    {
        CryptographicBuffer.CopyToByteArray(buffer, out var data);
        return data;
    }

    public static async Task<Peripheral[]> Scan()
    {
        var devices = new Dictionary<ulong, Peripheral>();
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        watcher.Received += (_, args) =>
        {
            var name = args.Advertisement.LocalName;
            var services = args.Advertisement.ServiceUuids;
            if (string.IsNullOrWhiteSpace(name) && !services.Contains(Uuid(0x1826)) && !services.Contains(Uuid(0x180d))) return;
            lock (devices)
            {
                if (string.IsNullOrWhiteSpace(name) && devices.ContainsKey(args.BluetoothAddress)) return;
                devices[args.BluetoothAddress] = new(args.BluetoothAddress, string.IsNullOrWhiteSpace(name) ? "BLE" : name);
            }
        };
        watcher.Start();
        try { await Task.Delay(6500); }
        finally { watcher.Stop(); }
        lock (devices) return devices.Values.OrderBy(device => device.Name).ToArray();
    }

    readonly Action<string> log;
    BluetoothLEDevice? device;
    GattDeviceService? service;
    GattCharacteristic? sensor, control;
    volatile TaskCompletionSource<byte>? pending;
    volatile byte opcode;
    public bool OwnsControl { get; private set; }
    public bool Connected => device?.ConnectionStatus == BluetoothConnectionStatus.Connected;
    int power, rpm, pulse;
    long powerAt, cadenceAt, pulseAt;
    public int? Power => Connected && Environment.TickCount64 - powerAt < 3500 && powerAt != 0 ? power : null;
    public int? Rpm => Connected && Environment.TickCount64 - cadenceAt < 3500 && cadenceAt != 0 ? rpm : null;
    public int? Pulse => Connected && Environment.TickCount64 - pulseAt < 6000 && pulseAt != 0 ? pulse : null;

    public Radio(Action<string> log) => this.log = log;

    public async Task Connect(Peripheral peripheral, bool heart)
    {
        device = await BluetoothLEDevice.FromBluetoothAddressAsync(peripheral.Address) ?? throw new IOException("设备不可用，请唤醒并重扫");
        var services = await device.GetGattServicesForUuidAsync(Uuid(heart ? 0x180d : 0x1826), BluetoothCacheMode.Uncached);
        service = services.Services.FirstOrDefault() ?? throw new IOException($"未发现 {(heart ? "心率" : "FTMS")} 服务：{services.Status}");
        var result = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
        log("GATT " + result.Status + " " + string.Join(" ", result.Characteristics.Select(item => item.Uuid.ToString()[4..8])));
        GattCharacteristic Find(int uuid) => result.Characteristics.FirstOrDefault(item => item.Uuid == Uuid(uuid)) ?? throw new IOException($"缺少特征 {uuid:X4}");
        sensor = Find(heart ? 0x2a37 : 0x2ad2);
        sensor.ValueChanged += Data;
        Check(await sensor.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify));
        if (heart) return;
        control = Find(0x2ad9);
        control.ValueChanged += Reply;
        Check(await control.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Indicate));
    }

    static void Check(GattCommunicationStatus status)
    {
        if (status != GattCommunicationStatus.Success) throw new IOException("GATT: " + status);
    }

    void Data(GattCharacteristic source, GattValueChangedEventArgs args)
    {
        var data = Bytes(args.CharacteristicValue);
        var now = Environment.TickCount64;
        if (source.Uuid == Uuid(0x2a37))
        {
            if (Protocol.Heart(data) is int value) { pulse = value; pulseAt = now; }
            return;
        }
        var sample = Protocol.Bike(data);
        if (sample.Power is int watts) { power = watts; powerAt = now; }
        if (sample.Cadence is int cadence) { rpm = cadence; cadenceAt = now; }
    }

    void Reply(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        var bytes = Bytes(args.CharacteristicValue);
        if (bytes.Length >= 3 && bytes[0] == 0x80 && bytes[1] == opcode) pending?.TrySetResult(bytes[2]);
    }

    async Task Command(byte[] data)
    {
        if (control == null || !Connected) throw new IOException("骑行台已断开");
        if (pending != null) throw new IOException("指令仍在执行");
        var reply = new TaskCompletionSource<byte>(TaskCreationOptions.RunContinuationsAsynchronously);
        opcode = data[0];
        pending = reply;
        try
        {
            log("FTMS → " + Convert.ToHexString(data));
            Check(await control.WriteValueAsync(CryptographicBuffer.CreateFromByteArray(data), GattWriteOption.WriteWithResponse).AsTask().WaitAsync(TimeSpan.FromSeconds(4)));
            var status = await reply.Task.WaitAsync(TimeSpan.FromSeconds(4));
            log($"FTMS ← {opcode:X2} {status:X2}");
            if (status != 1) throw new IOException($"骑行台拒绝 {opcode:X2}，结果 {status:X2}");
        }
        finally { pending = null; }
    }

    public async Task Start(int target)
    {
        var command = Protocol.Power(target);
        if (!OwnsControl) { await Command([0]); OwnsControl = true; }
        await Command(command);
        await Command([7]);
    }

    public Task Set(int watts) => Command(Protocol.Power(watts));
    public Task Pause() => Command([8, 2]);
    public Task Stop() => Command([8, 1]);
    public void Dispose()
    {
        if (sensor != null) sensor.ValueChanged -= Data;
        if (control != null) control.ValueChanged -= Reply;
        service?.Dispose();
        device?.Dispose();
        device = null;
        service = null;
        sensor = control = null;
        OwnsControl = false;
    }
}
