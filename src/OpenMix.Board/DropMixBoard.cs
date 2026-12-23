#if WINDOWS
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;
#endif

namespace OpenMix.Board;

/// <summary>Windows (WinRT GATT) driver for the physical DropMix board. Scans for the
/// board by its card-service UUID / name, connects, subscribes to notifications, and
/// exposes the reverse-engineered protocol: poll the slots, detect card add/remove,
/// drive the LEDs, read the battery and firmware, and relay the EQ button.
///
/// Not yet tested against hardware (no board available during development); the wire
/// protocol matches the RE notes and the pure layer in <see cref="BoardProtocol"/>.
///
/// On other platforms (Linux) only the bridge works (<see cref="ConnectViaLinkAsync"/>): the local radio code is
/// Windows-only (<c>#if WINDOWS</c>).</summary>
public sealed class DropMixBoard : IAsyncDisposable
{
#if WINDOWS
    private BluetoothLEDevice? _device;
    private GattDeviceService? _svc;
    private GattCharacteristic? _reqOp, _dataTx, _opSts, _btnSts, _imdLed, _ledBrtSeq, _ledTime, _battery, _firmware;
#endif
    /// <summary>Set when the board is reached through a bridge (a phone) instead of this PC's radio.</summary>
    private IBoardLink? _link;
    private bool _ready;

    private readonly SemaphoreSlim _reqLock = new(1, 1);
    private readonly BoardProtocol.FrameReassembler _reassembler = new();
    private readonly SlotTracker _tracker = new();
    private TaskCompletionSource<BoardProtocol.Frame>? _pending;

    public event Action<CardEvent>? CardChanged;

    /// <summary>While true, slot polling pauses (the app suppresses card-count requests during the wheel,
    /// coin flip and Clash start) and resumes reading afterwards.</summary>
    public Func<bool>? SuspendPolling { get; set; }

    /// <summary>What the tracker believes is on each game slot (bottom → top).</summary>
    public IReadOnlyList<Cti>[] Contents() => Enumerable.Range(0, 5).Select(i => _tracker.Contents((Slot)i)).ToArray();
    public int CardCount => Contents().Sum(c => c.Count);

    /// <summary>Seed the tracker with known stacks (after a reconnect).</summary>
    public void Seed(IReadOnlyList<Cti>[] stacks) { for (int i = 0; i < 5 && i < stacks.Length; i++) _tracker.Seed((Slot)i, stacks[i]); }

    /// <summary>BluetoothBoardReader kAutomatic read size: Tiny if &lt;10 cards and no stack ≥4; Small if a stack has
    /// 4–6 or there are 10–24 cards; Medium if &lt;45 cards and no stack ≥10; else Large.</summary>
    public static BoardProtocol.ReadSize AutoReadSize(int total, int tallest) =>
        total < 10 && tallest < 4 ? BoardProtocol.ReadSize.Tiny
        : tallest <= 6 && total < 25 ? BoardProtocol.ReadSize.Small
        : total < 45 && tallest < 10 ? BoardProtocol.ReadSize.Medium
        : BoardProtocol.ReadSize.Large;
    public event Action<SlotContents>? SlotResynced;
    public event Action<BoardButton>? ButtonPressed;
    public event Action<int>? BatteryLevelChanged;      // percent
    public event Action<string>? Log;
    /// <summary>Raw traffic trace (hex), for tuning against hardware. Null = off.</summary>
    public Action<string>? Trace { get; set; }
    /// <summary>Raised when the BLE link drops after a successful connect.</summary>
    public event Action? Disconnected;
#if WINDOWS
    public string? DeviceName => _link?.Name ?? _device?.Name;
#else
    public string? DeviceName => _link?.Name;
#endif

    public string? FirmwareVersion { get; private set; }
#if WINDOWS
    public bool IsConnected => _link != null ? _link.IsConnected : _device?.ConnectionStatus == BluetoothConnectionStatus.Connected;
#else
    public bool IsConnected => _link != null && _link.IsConnected;
#endif

    // ---- connection ------------------------------------------------------------

    /// <summary>Scan for a board and connect. Returns false on timeout.</summary>
    /// <summary>GetBluetoothRSSIConnectThreshold: adverts weaker than this (dBm) don't connect (-60); the connect
    /// panel's retry sets IgnoreRssi (the original's threshold -999).</summary>
    public int RssiThreshold { get; set; } = -60;
    public bool IgnoreRssi { get; set; }
    /// <summary>A board was heard but too far away (BluetoothConnectionChecker OutOfRange).</summary>
    public event Action<short>? OutOfRange;
    /// <summary>BluetoothBoardReader: not board-ready within 8 s of connecting → disconnect, connection failed.</summary>
    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(8);

#if WINDOWS
    /// <summary>Find a board and connect. Boards already paired with Windows are opened directly first
    /// (see <see cref="FindPairedBoardsAsync"/>); otherwise scan adverts. Returns false if none got ready.</summary>
    public async Task<bool> ConnectAsync(TimeSpan timeout, bool includeOta = false)
    {
        ConnectFailed = false;

        // 1) Paired boards. Once the board is paired in Windows Settings, Windows often keeps (or
        //    re-opens) a link to it, and a connected board stops advertising, so the scan below never
        //    hears it. Opening it by its device id works whether or not it's advertising.
        foreach (var info in await FindPairedBoardsAsync(includeOta).ConfigureAwait(false))
        {
            BluetoothLEDevice? dev = null;
            try { dev = await BluetoothLEDevice.FromIdAsync(info.Id); }
            catch (Exception ex) { Log?.Invoke($"paired board '{info.Name}': {ex.Message}"); }
            if (dev == null) { Log?.Invoke($"paired board '{info.Name}' could not be opened"); continue; }
            ulong pairedAddress = dev.BluetoothAddress;
            Log?.Invoke($"paired board '{info.Name}' ({pairedAddress:X12}, link {dev.ConnectionStatus})");
            _securityFailure = false;
            if (await TryGetReadyAsync(dev).ConfigureAwait(false)) return true;
            if (_securityFailure && await RepairAndRetryAsync(pairedAddress).ConfigureAwait(false)) return true;
            // Usually it's switched off, out of range, or held by the phone app; fall through to the scan.
            Log?.Invoke($"paired board '{info.Name}' didn't answer; scanning instead");
        }

        // 2) Advertising boards (not yet paired, or paired but idle and advertising).
        ulong address = await ScanForBoardAsync(timeout, includeOta).ConfigureAwait(false);
        if (address == 0) return false;
        BluetoothLEDevice? found = null;
        try { found = await BluetoothLEDevice.FromBluetoothAddressAsync(address); }
        catch (Exception ex) { Log?.Invoke($"FromBluetoothAddressAsync: {ex.Message}"); }
        if (found == null) { Log?.Invoke("FromBluetoothAddressAsync returned null"); ConnectFailed = true; return false; }
        _justPaired = false; _securityFailure = false;
        bool ok = await TryGetReadyAsync(found).ConfigureAwait(false);
        if (!ok && _securityFailure)
            ok = await RepairAndRetryAsync(address).ConfigureAwait(false);
        else if (!ok && _justPaired)
        {
            // Windows re-enumerates a device when it bonds; the object opened before pairing can stop
            // answering GATT calls. Reopen it and try once more now that it's paired.
            Log?.Invoke("retrying with a fresh connection after pairing");
            await Task.Delay(1500).ConfigureAwait(false);
            BluetoothLEDevice? again = null;
            try { again = await BluetoothLEDevice.FromBluetoothAddressAsync(address); }
            catch (Exception ex) { Log?.Invoke($"reopen: {Describe(ex)}"); }
            if (again != null) ok = await TryGetReadyAsync(again).ConfigureAwait(false);
        }
        ConnectFailed = !ok;
        return ok;
    }
#else
    /// <summary>No local Bluetooth driver on this platform: use the phone bridge (<c>--bridge</c>/<c>--ipad</c>).</summary>
    public Task<bool> ConnectAsync(TimeSpan timeout, bool includeOta = false)
    {
        Log?.Invoke("this PC's Bluetooth isn't supported on this OS; reach the board through the phone bridge (--bridge or --ipad)");
        ConnectFailed = true;
        return Task.FromResult(false);
    }

#endif
    /// <summary>Use a board reached through a bridge (see <see cref="IBoardLink"/>); the bridge has already
    /// connected and subscribed. Everything after this (polling, lights, battery) works as with a local board.</summary>
    public Task<bool> ConnectViaLinkAsync(IBoardLink link)
    {
        _link = link;
        link.Received += OnLinkReceived;
        link.Closed += () => { if (_ready) { _ready = false; Disconnected?.Invoke(); } };
        FirmwareVersion = link.Firmware;
        _ready = link.IsConnected;
        Log?.Invoke(_ready ? $"connected to {link.Name} through the phone bridge (fw {FirmwareVersion ?? "?"})" : "bridge closed before it was ready");
        return Task.FromResult(_ready);
    }

    private void OnLinkReceived(Guid c, byte[] data)
    {
        if (c == BoardUuids.DataTx) HandleDataTx(data);
        else if (c == BoardUuids.BtnSts) HandleButton(data);
        else if (c == BoardUuids.OpSts) Trace?.Invoke($"rx OP_STS {Hex(data)}");
    }

    /// <summary>The last attempt found a board but couldn't get it ready (the panel's "ERROR CONNECTING").</summary>
    public bool ConnectFailed { get; private set; }

#if WINDOWS
    /// <summary>Paired Bluetooth LE devices whose Windows name looks like a board ("DropMix …").</summary>
    public async Task<IReadOnlyList<DeviceInformation>> FindPairedBoardsAsync(bool includeOta = false)
    {
        try
        {
            var all = await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true));
            var boards = all.Where(d => IsBoardName(d.Name, includeOta)).ToList();
            if (boards.Count > 0) Log?.Invoke($"paired boards: {string.Join(", ", boards.Select(b => $"'{b.Name}'"))}");
            return boards;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"paired-device lookup failed: {ex.Message}");
            return Array.Empty<DeviceInformation>();
        }
    }

    internal static bool IsBoardName(string? name, bool includeOta) =>
        !string.IsNullOrEmpty(name)
        && (name.StartsWith(BoardUuids.NamePrefix, StringComparison.OrdinalIgnoreCase)
            || (includeOta && name.Equals(BoardUuids.OtaName, StringComparison.OrdinalIgnoreCase)));

    /// <summary>BluetoothBoardReader: board-ready within <see cref="ReadyTimeout"/> or give up and drop the link.</summary>
    private async Task<bool> TryGetReadyAsync(BluetoothLEDevice dev)
    {
        var ready = ConnectToAsync(dev);
        if (await Task.WhenAny(ready, Task.Delay(ReadyTimeout)).ConfigureAwait(false) != ready)
        {
            Log?.Invoke("BLE Connect: connection failed (not ready within 8 s)");
            DropDevice(dev);
            _ = ready.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return false;
        }
        bool ok;
        try { ok = await ready.ConfigureAwait(false); }
        catch (Exception ex) { Log?.Invoke($"BLE Connect: {Describe(ex)}"); ok = false; }
        if (!ok) DropDevice(dev);
        return ok;
    }

    /// <summary>Give Windows time to drop the link after our handles are closed (up to 5 s).</summary>
    private static async Task WaitForDisconnectAsync(ulong address)
    {
        for (int i = 0; i < 10; i++)
        {
            await Task.Delay(500).ConfigureAwait(false);
            using var probe = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
            if (probe == null || probe.ConnectionStatus == BluetoothConnectionStatus.Disconnected) break;
        }
        await Task.Delay(1000).ConfigureAwait(false);
    }

    private static string Describe(Exception ex) =>
        $"{ex.GetType().Name} 0x{ex.HResult:X8}{(string.IsNullOrWhiteSpace(ex.Message) ? "" : " " + ex.Message.Trim())}";

    private bool _justPaired;
    /// <summary>The last setup attempt failed because the link wasn't encrypted/authenticated.</summary>
    private bool _securityFailure;

    /// <summary>ATT security errors (HRESULT 0x8065xxxx = ATT error xx): insufficient authentication (05),
    /// authorization (08), encryption key size (0C) or encryption (0F).</summary>
    private static bool IsSecurityError(Exception ex) =>
        (uint)ex.HResult is 0x80650005 or 0x80650008 or 0x8065000C or 0x8065000F;

    /// <summary>Windows holds a bond the board no longer honours (it reported insufficient encryption):
    /// remove the pairing, then reopen and pair from scratch, once.</summary>
    private async Task<bool> RepairAndRetryAsync(ulong address)
    {
        try
        {
            // a) clean reconnect: close every handle so the link drops, then reopen; a bonded link should come
            //    up encrypted with the stored key from the start.
            Log?.Invoke("link isn't encrypted; reconnecting cleanly with the saved pairing");
            await WaitForDisconnectAsync(address).ConfigureAwait(false);
            var again = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
            if (again != null)
            {
                _securityFailure = false;
                if (await TryGetReadyAsync(again).ConfigureAwait(false)) return true;
                if (!_securityFailure) return false;
            }

            // b) remove the pairing and pair from scratch
            Log?.Invoke("still not encrypted; removing the Windows pairing and pairing again");
            using (var old = await BluetoothLEDevice.FromBluetoothAddressAsync(address))
            {
                if (old?.DeviceInformation.Pairing.IsPaired == true)
                {
                    var u = await old.DeviceInformation.Pairing.UnpairAsync();
                    Log?.Invoke($"unpair: {u.Status}");
                }
            }
            await Task.Delay(2000).ConfigureAwait(false);
            var fresh = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
            if (fresh == null) { Log?.Invoke("board not reachable after unpairing; it'll be found by the next scan"); return false; }
            _securityFailure = false;
            return await TryGetReadyAsync(fresh).ConfigureAwait(false);
        }
        catch (Exception ex) { Log?.Invoke($"re-pair: {Describe(ex)}"); return false; }
    }

    private void DropDevice(BluetoothLEDevice dev)
    {
        if (ReferenceEquals(_device, dev))
        {
            _device = null;
            try { _svc?.Dispose(); } catch { }   // an open service keeps Windows' GATT session (and link) alive
            _svc = null;
        }
        try { dev.Dispose(); } catch { }
    }

    async Task<bool> ConnectToAsync(BluetoothLEDevice dev)
    {
        string step = "opening";
        try
        {
            _device = dev;
            dev.ConnectionStatusChanged += (d, _) =>
            {
                Log?.Invoke($"link {d.ConnectionStatus}");
                if (d.ConnectionStatus == BluetoothConnectionStatus.Disconnected && _ready) { _ready = false; Disconnected?.Invoke(); }
            };
            step = "pairing";
            await EnsurePairedAsync(dev).ConfigureAwait(false);
            // The app calls requestConnectionPriority(HIGH) after connecting; the Windows 11 equivalent is the
            // throughput-optimised connection interval, which keeps LED/poll writes from queueing.
            try
            {
                if (Windows.Foundation.Metadata.ApiInformation.IsMethodPresent("Windows.Devices.Bluetooth.BluetoothLEDevice", "RequestPreferredConnectionParameters"))
                {
                    var r = dev.RequestPreferredConnectionParameters(BluetoothLEPreferredConnectionParameters.ThroughputOptimized);
                    Log?.Invoke($"connection priority: {r.Status}");
                }
            }
            catch (Exception ex) { Log?.Invoke($"connection priority: {ex.Message}"); }

            step = "finding the card service";
            var svcResult = await dev.GetGattServicesForUuidAsync(BoardUuids.Service, BluetoothCacheMode.Uncached);
            if (svcResult.Status != GattCommunicationStatus.Success || svcResult.Services.Count == 0)
            {
                Log?.Invoke($"card service not found ({svcResult.Status})");
                return false;
            }
            GattDeviceService svc = svcResult.Services[0];
            if (!ReferenceEquals(_device, dev)) return false;   // timed out and dropped meanwhile
            _svc = svc;

            step = "reading characteristics";
            _reqOp     = await GetChar(svc, BoardUuids.ReqOp);
            _dataTx    = await GetChar(svc, BoardUuids.DataTx);
            _opSts     = await GetChar(svc, BoardUuids.OpSts);
            _btnSts    = await GetChar(svc, BoardUuids.BtnSts);
            _imdLed    = await GetChar(svc, BoardUuids.ImdLed);
            _ledBrtSeq = await GetChar(svc, BoardUuids.LedBrtSeq);
            _ledTime   = await GetChar(svc, BoardUuids.LedTime);

            if (_reqOp == null || _dataTx == null || _opSts == null)
            {
                Log?.Invoke("required characteristics missing");
                return false;
            }

            // Default (Plain) leaves it to Windows to raise security when the board rejects a request; some
            // adapters (seen on a Qualcomm QCA9377) never manage that. EncryptionRequired makes Windows
            // encrypt the link before each operation instead.
            step = "requesting encryption";
            foreach (var c in new[] { _reqOp, _dataTx, _opSts, _btnSts, _imdLed, _ledBrtSeq, _ledTime })
                if (c != null) try { c.ProtectionLevel = GattProtectionLevel.EncryptionRequired; } catch (Exception ex) { Log?.Invoke($"protection level: {Describe(ex)}"); }
            await LogPairingStateAsync(dev).ConfigureAwait(false);

            step = "subscribing";
            _dataTx.ValueChanged += OnDataTx;
            await Subscribe(_dataTx);
            await Subscribe(_opSts!);
            if (_btnSts != null) { _btnSts.ValueChanged += OnButton; await Subscribe(_btnSts); }

            foreach (var (n, c) in new[] { ("REQ_OP", _reqOp), ("DATA_TX", _dataTx), ("OP_STS", _opSts), ("BTN_STS", _btnSts), ("IMD_LED", _imdLed), ("LED_BRT_SEQ", _ledBrtSeq), ("LED_TIME", _ledTime) })
                Trace?.Invoke($"{n}: {(c == null ? "missing" : c.CharacteristicProperties.ToString())}");
            _opSts.ValueChanged += (_, a) => Trace?.Invoke($"rx OP_STS {Hex(ToBytes(a.CharacteristicValue))}");

            step = "reading device info";
            try { await LoadDeviceInfoAsync(); }
            catch (Exception ex) { Log?.Invoke($"device info skipped: {Describe(ex)}"); }   // optional extras
            if (!ReferenceEquals(_device, dev)) return false;
            _ready = true;
            Log?.Invoke($"connected to {dev.Name} (fw {FirmwareVersion ?? "?"})");
            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"failed while {step}: {Describe(ex)}");
            if (IsSecurityError(ex)) _securityFailure = true;
            return false;
        }
    }

    /// <summary>The board only allows bonded links. Pair from code (Just Works / confirm) so a
    /// console or headless host needs no trip to Windows Settings; already-paired boards skip this.</summary>
    private async Task EnsurePairedAsync(BluetoothLEDevice dev)
    {
        var pairing = dev.DeviceInformation.Pairing;
        if (pairing.IsPaired) { Log?.Invoke("already paired"); return; }
        if (!pairing.CanPair) { Log?.Invoke("board reports it cannot pair; trying unpaired"); return; }
        Log?.Invoke("pairing...");
        var custom = pairing.Custom;
        void OnReq(DeviceInformationCustomPairing s, DevicePairingRequestedEventArgs e) => e.Accept();
        custom.PairingRequested += OnReq;
        try
        {
            var r = await custom.PairAsync(DevicePairingKinds.ConfirmOnly | DevicePairingKinds.None, DevicePairingProtectionLevel.Encryption);
            Log?.Invoke($"pairing (encrypted): {r.Status}");
            if (r.Status != DevicePairingResultStatus.Paired && r.Status != DevicePairingResultStatus.AlreadyPaired)
            {
                r = await custom.PairAsync(DevicePairingKinds.ConfirmOnly | DevicePairingKinds.None, DevicePairingProtectionLevel.None);
                Log?.Invoke($"pairing (no protection): {r.Status}");
            }
            if (r.Status == DevicePairingResultStatus.Paired) _justPaired = true;
        }
        finally { custom.PairingRequested -= OnReq; }
    }

#endif
    private static string Hex(byte[] b) => Convert.ToHexString(b);

#if WINDOWS
    private async Task<ulong> ScanForBoardAsync(TimeSpan timeout, bool includeOta)
    {
        var tcs = new TaskCompletionSource<ulong>();
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        void OnReceived(BluetoothLEAdvertisementWatcher w, BluetoothLEAdvertisementReceivedEventArgs e)
        {
            bool hasService = e.Advertisement.ServiceUuids.Contains(BoardUuids.Service);
            string name = e.Advertisement.LocalName ?? "";
            bool nameOk = name.StartsWith(BoardUuids.NamePrefix, StringComparison.OrdinalIgnoreCase)
                          || (includeOta && name == BoardUuids.OtaName);
            if (hasService || nameOk)
            {
                if (!IgnoreRssi && e.RawSignalStrengthInDBm < RssiThreshold) { OutOfRange?.Invoke(e.RawSignalStrengthInDBm); return; }
                Log?.Invoke($"found '{name}' ({e.BluetoothAddress:X12}, rssi {e.RawSignalStrengthInDBm})");
                tcs.TrySetResult(e.BluetoothAddress);
            }
        }
        watcher.Received += OnReceived;
        watcher.Start();
        try
        {
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout)).ConfigureAwait(false);
            return done == tcs.Task ? tcs.Task.Result : 0UL;
        }
        finally { watcher.Received -= OnReceived; watcher.Stop(); }
    }

    private async Task<GattCharacteristic?> GetChar(GattDeviceService svc, Guid uuid)
    {
        var r = await svc.GetCharacteristicsForUuidAsync(uuid, BluetoothCacheMode.Uncached);
        if (r.Status == GattCommunicationStatus.Success && r.Characteristics.Count > 0) return r.Characteristics[0];
        Log?.Invoke($"characteristic {uuid.ToString()[..8]}: {r.Status}{(r.ProtocolError is byte pe ? $" (ATT 0x{pe:X2})" : "")}, {r.Characteristics?.Count ?? 0} found");
        return null;
    }

    private async Task Subscribe(GattCharacteristic c)
    {
        var kind = c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify)
            ? GattClientCharacteristicConfigurationDescriptorValue.Notify
            : GattClientCharacteristicConfigurationDescriptorValue.Indicate;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                var st = await c.WriteClientCharacteristicConfigurationDescriptorAsync(kind);
                if (st != GattCommunicationStatus.Success)
                    throw new IOException($"subscribe {c.Uuid.ToString()[..8]}: {st}");   // without it no card data arrives
                return;
            }
            catch (Exception ex) when (IsSecurityError(ex) && attempt < 3)
            {
                // Right after connecting, Windows may still be bringing up encryption on the link.
                Log?.Invoke($"subscribe {c.Uuid.ToString()[..8]}: not encrypted yet, retrying ({attempt})");
                await Task.Delay(750).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsSecurityError(ex))
            {
                Log?.Invoke($"subscribe {c.Uuid.ToString()[..8]}: still not encrypted; writing its config descriptor with encryption required");
                await SubscribeViaDescriptorAsync(c, kind).ConfigureAwait(false);   // throws if that fails too
                return;
            }
        }
    }

    /// <summary>Write the Client Characteristic Configuration descriptor directly, with the descriptor's own
    /// ProtectionLevel set to EncryptionRequired so Windows encrypts the link first. If that works, repeat the
    /// normal subscribe so Windows registers it (the link is encrypted by then).</summary>
    private async Task SubscribeViaDescriptorAsync(GattCharacteristic c, GattClientCharacteristicConfigurationDescriptorValue kind)
    {
        var dr = await c.GetDescriptorsForUuidAsync(GattDescriptorUuids.ClientCharacteristicConfiguration, BluetoothCacheMode.Uncached);
        if (dr.Status != GattCommunicationStatus.Success || dr.Descriptors.Count == 0)
            throw new IOException($"config descriptor for {c.Uuid.ToString()[..8]}: {dr.Status}");
        var d = dr.Descriptors[0];
        d.ProtectionLevel = GattProtectionLevel.EncryptionRequired;
        byte[] value = kind == GattClientCharacteristicConfigurationDescriptorValue.Indicate ? new byte[] { 0x02, 0x00 } : new byte[] { 0x01, 0x00 };
        var wr = await d.WriteValueWithResultAsync(CryptographicBuffer.CreateFromByteArray(value));
        Log?.Invoke($"descriptor write: {wr.Status}{(wr.ProtocolError is byte pe ? $" (ATT 0x{pe:X2})" : "")}");
        if (wr.Status != GattCommunicationStatus.Success)
            throw new IOException($"descriptor write {c.Uuid.ToString()[..8]}: {wr.Status}");
        try
        {
            var st = await c.WriteClientCharacteristicConfigurationDescriptorAsync(kind);
            Log?.Invoke($"subscribe {c.Uuid.ToString()[..8]} after encrypting: {st}");
        }
        catch (Exception ex) { Log?.Invoke($"subscribe {c.Uuid.ToString()[..8]} after encrypting: {Describe(ex)} (keeping the direct descriptor write)"); }
    }

    /// <summary>What Windows thinks of the bond: paired or not, and at what protection level.</summary>
    private async Task LogPairingStateAsync(BluetoothLEDevice dev)
    {
        try
        {
            var info = await DeviceInformation.CreateFromIdAsync(dev.DeviceId);
            Log?.Invoke($"bond: paired={info.Pairing.IsPaired}, protection={info.Pairing.ProtectionLevel}, address={dev.BluetoothAddress:X12} ({dev.BluetoothAddressType})");
        }
        catch (Exception ex) { Log?.Invoke($"bond state: {Describe(ex)}"); }
    }

    private async Task LoadDeviceInfoAsync()
    {
        if (_device == null) return;
        var dis = await _device.GetGattServicesForUuidAsync(BoardUuids.DeviceInfoService);
        if (dis.Status == GattCommunicationStatus.Success && dis.Services.Count > 0)
        {
            _firmware = await GetChar(dis.Services[0], BoardUuids.FirmwareRevision);
            if (_firmware != null)
            {
                var rd = await _firmware.ReadValueAsync(BluetoothCacheMode.Uncached);
                if (rd.Status == GattCommunicationStatus.Success)
                    FirmwareVersion = DataReader.FromBuffer(rd.Value).ReadString(rd.Value.Length);
            }
        }
        var bat = await _device.GetGattServicesForUuidAsync(BoardUuids.BatteryService);
        if (bat.Status == GattCommunicationStatus.Success && bat.Services.Count > 0)
            _battery = await GetChar(bat.Services[0], BoardUuids.BatteryLevel);
    }

    // ---- request / response ----------------------------------------------------

    private void OnDataTx(GattCharacteristic sender, GattValueChangedEventArgs args) => HandleDataTx(ToBytes(args.CharacteristicValue));

#endif
    private void HandleDataTx(byte[] raw)
    {
        Trace?.Invoke($"rx DATA_TX {Hex(raw)}");
        BoardProtocol.Frame? frame = _reassembler.Feed(raw);
        if (_reassembler.NeedsContinue)
        {
            // pull the next fragment
            WriteCharAsync(BoardUuids.OpSts, BoardProtocol.ContinueCommand.ToArray()).ContinueWith(t => Log?.Invoke($"continue failed: {t.Exception?.InnerException?.Message}"), TaskContinuationOptions.OnlyOnFaulted);
            return;
        }
        if (frame is { } f) _pending?.TrySetResult(f);
    }

#if WINDOWS
    private void OnButton(GattCharacteristic sender, GattValueChangedEventArgs args) => HandleButton(ToBytes(args.CharacteristicValue));

#endif
    private void HandleButton(byte[] b)
    {
        Trace?.Invoke($"rx BTN_STS {Hex(b)}");
        if (b.Length > 0 && Enum.IsDefined(typeof(BoardButton), (int)b[0]))
            ButtonPressed?.Invoke((BoardButton)b[0]);
    }

    /// <summary>Send a request on REQ_OP and await the matching reassembled response.</summary>
    private async Task<BoardProtocol.Frame> RequestAsync(byte[] request, TimeSpan? timeout = null)
    {
        await _reqLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _pending = new TaskCompletionSource<BoardProtocol.Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
            await WriteCharAsync(BoardUuids.ReqOp, request).ConfigureAwait(false);
            var done = await Task.WhenAny(_pending.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(2)))
                                 .ConfigureAwait(false);
            if (done != _pending.Task) throw new TimeoutException($"no response to op 0x{request[0]:X2}");
            return _pending.Task.Result;
        }
        finally { _pending = null; _reqLock.Release(); }
    }

    // ---- high-level operations -------------------------------------------------

    /// <summary>Poll all slots once; emit card add/remove events, resolving ambiguous
    /// changes with an A5 full read.</summary>
    public async Task PollAsync()
    {
        var (total, tallest) = _tracker.Heights();
        var poll = await RequestAsync(BoardProtocol.BuildPoll(0x1F, AutoReadSize(total, tallest)));
        if (poll.Opcode != BoardProtocol.OpPoll) return;
        var summaries = BoardProtocol.ParsePoll(poll.Payload);

        var events = _tracker.Update(summaries, out var needFull);
        foreach (var ev in events) CardChanged?.Invoke(ev);

        foreach (var slot in needFull)
        {
            var read = await RequestAsync(BoardProtocol.BuildReadCtis(BoardProtocol.SlotMaskBit(slot)));
            if (read.Opcode != BoardProtocol.OpReadCtis) continue;
            var ctis = BoardProtocol.ParseCtis(read.Payload);
            foreach (var ev in _tracker.ApplyFullRead(slot, ctis)) CardChanged?.Invoke(ev);
            SlotResynced?.Invoke(new SlotContents(slot, ctis));
        }
    }

    /// <summary>Continuously poll until the token is cancelled.</summary>
    public async Task RunPollLoopAsync(TimeSpan interval, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { if (SuspendPolling?.Invoke() != true) await PollAsync(); }
            catch (Exception ex) { Log?.Invoke($"poll error: {ex.Message}"); }
            try { await Task.Delay(interval, token); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Read the 64-bit UIDs of the cards in a slot (A4).</summary>
    public async Task<ulong[]> ReadUidsAsync(Slot slot)
    {
        var f = await RequestAsync(BoardProtocol.BuildReadUids(BoardProtocol.SlotMaskBit(slot)));
        return f.Opcode == BoardProtocol.OpReadUids ? BoardProtocol.ParseUids(f.Payload) : Array.Empty<ulong>();
    }

    /// <summary>Request the ECDSA signature bytes for a card UID (A6). A 3-byte payload
    /// means the board reported failure (returns empty).</summary>
    public async Task<byte[]> ReadSignatureAsync(ulong uid, TimeSpan? timeout = null)
    {
        var f = await RequestAsync(BoardProtocol.BuildSignatureRequest(uid), timeout ?? TimeSpan.FromSeconds(4));
        return f.Payload.Length <= 3 ? Array.Empty<byte>() : f.Payload;
    }

    public Task SetLedsAsync(IReadOnlyList<LedColor> leds10) =>
        WriteCharAsync(BoardUuids.ImdLed, BoardProtocol.EncodeImmediateLeds(leds10));

    /// <summary>IMD_LED with 20 pre-encoded bytes (see <see cref="BoardLeds"/>).</summary>
    public Task SetLedsRawAsync(byte[] bytes20) => WriteCharAsync(BoardUuids.ImdLed, bytes20, optional: true);

    /// <summary>LED_BRT_SEQ with 20 pre-encoded bytes (5 slots × 8 nibbles).</summary>
    public Task SetBrightnessRawAsync(byte[] bytes20) => WriteCharAsync(BoardUuids.LedBrtSeq, bytes20, optional: true);

    public Task SetBrightnessSequenceAsync(float[][] perSlot8) =>
        WriteCharAsync(BoardUuids.LedBrtSeq, BoardProtocol.EncodeBrightnessSeq(perSlot8));

    public Task SetLedStepTimeAsync(byte value = 0x14) =>
        WriteCharAsync(BoardUuids.LedTime, BoardProtocol.LedTime(value), optional: true);

    public async Task<int> ReadBatteryPercentAsync()
    {
        if (_link != null)
        {
            byte[] b;
            try { b = await _link.ReadAsync(BoardUuids.BatteryLevel).ConfigureAwait(false); }
            catch (Exception ex) { Trace?.Invoke($"battery: {ex.Message}"); return -1; }
            if (b.Length == 0) return -1;
            BatteryLevelChanged?.Invoke(b[0]);
            return b[0];
        }
#if WINDOWS
        if (_battery == null) return -1;
        var rd = await _battery.ReadValueAsync(BluetoothCacheMode.Uncached);
        if (rd.Status != GattCommunicationStatus.Success || rd.Value.Length == 0) return -1;
        int pct = ToBytes(rd.Value)[0];
        BatteryLevelChanged?.Invoke(pct);
        return pct;
#else
        return -1;
#endif
    }

    // ---- buffer helpers --------------------------------------------------------

    /// <summary>Write through the bridge when there is one, else to the local characteristic. Optional
    /// characteristics the board doesn't have are skipped (lights); required ones throw.</summary>
    private Task WriteCharAsync(Guid uuid, byte[] data, bool optional = false)
    {
        if (_link != null)
        {
            Trace?.Invoke($"tx {uuid.ToString()[..8]} {Hex(data)} (bridge)");
            return _link.WriteAsync(uuid, data);
        }
#if WINDOWS
        if (LocalChar(uuid) is { } c) return WriteAsync(c, data);
#endif
        return optional ? Task.CompletedTask : Task.FromException(new IOException($"write {uuid.ToString()[..8]}: characteristic missing"));
    }

#if WINDOWS
    private GattCharacteristic? LocalChar(Guid uuid) =>
        uuid == BoardUuids.ReqOp ? _reqOp : uuid == BoardUuids.OpSts ? _opSts : uuid == BoardUuids.ImdLed ? _imdLed
        : uuid == BoardUuids.LedBrtSeq ? _ledBrtSeq : uuid == BoardUuids.LedTime ? _ledTime : null;

    private async Task WriteAsync(GattCharacteristic c, byte[] data)
    {
        IBuffer buf = CryptographicBuffer.CreateFromByteArray(data);
        var opt = c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Write)
            ? GattWriteOption.WriteWithResponse : GattWriteOption.WriteWithoutResponse;
        Trace?.Invoke($"tx {c.Uuid.ToString()[..8]} {Hex(data)}");
        var r = await c.WriteValueWithResultAsync(buf, opt);
        if (r.Status != GattCommunicationStatus.Success)
            throw new IOException($"write {c.Uuid.ToString()[..8]}: {r.Status}{(r.ProtocolError is byte e ? $" (0x{e:X2})" : "")}");
    }

    private static byte[] ToBytes(IBuffer buffer)
    {
        CryptographicBuffer.CopyToByteArray(buffer, out byte[] bytes);
        return bytes ?? Array.Empty<byte>();
    }
#endif

    public async ValueTask DisposeAsync()
    {
        try
        {
#if WINDOWS
            if (_dataTx != null) _dataTx.ValueChanged -= OnDataTx;
            if (_btnSts != null) _btnSts.ValueChanged -= OnButton;
#endif
            if (_link != null) { _link.Received -= OnLinkReceived; await _link.DisposeAsync(); }
#if WINDOWS
            _svc?.Dispose();
            _device?.Dispose();
#endif
        }
        catch { /* ignore */ }
    }
}
