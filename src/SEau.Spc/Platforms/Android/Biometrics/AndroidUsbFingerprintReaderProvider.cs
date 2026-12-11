using Android.App;
using Android.Content;
using Android.Hardware.Usb;
using SEau.Spc.Biometrics;

// 네임스페이스에 'Android' 를 쓰지 않는다 (Android.* 바인딩 네임스페이스와 충돌 방지)
namespace SEau.Spc.Platforms.Droid.Biometrics;

public sealed class UsbFingerprintOptions
{
    /// <summary>
    /// 지문 스캐너로 인식할 USB Vendor ID 목록. 비어 있으면 연결된 모든 USB 장치를 후보로 본다(개발용).
    /// 벤더 확정 후 해당 VID 만 넣는다.
    /// </summary>
    public HashSet<int> VendorIds { get; } = [];
}

/// <summary>
/// Android USB Host(OTG)로 연결된 지문 스캐너를 찾는다.
/// 장치 검색과 USB 권한 요청은 벤더와 무관하게 여기서 처리하고,
/// 캡처·템플릿 추출은 벤더 SDK 어댑터가 확정되면 Create() 에서 그 어댑터를 돌려준다.
/// </summary>
public sealed class AndroidUsbFingerprintReaderProvider(UsbFingerprintOptions options) : IFingerprintReaderProvider
{
    public ReaderTransport Transport => ReaderTransport.Usb;

    public Task<IReadOnlyList<ReaderInfo>> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        var manager = UsbHelper.Manager;
        var devices = manager?.DeviceList?.Values ?? Enumerable.Empty<UsbDevice>();

        IReadOnlyList<ReaderInfo> found = devices
            .Where(d => options.VendorIds.Count == 0 || options.VendorIds.Contains(d.VendorId))
            .Select(d => new ReaderInfo(
                ReaderId: UsbHelper.ReaderId(d),
                DisplayName: d.ProductName ?? $"USB {d.VendorId:X4}:{d.ProductId:X4}",
                Transport: ReaderTransport.Usb,
                Vendor: d.ManufacturerName,
                Model: d.ProductName))
            .ToList();

        return Task.FromResult(found);
    }

    public IFingerprintReader Create(ReaderInfo reader)
    {
        var device = UsbHelper.Manager?.DeviceList?.Values.FirstOrDefault(d => UsbHelper.ReaderId(d) == reader.ReaderId)
            ?? throw new InvalidOperationException($"USB device {reader.ReaderId} is no longer attached.");

        // TODO(벤더 확정 후): return new {Vendor}UsbFingerprintReader(device, reader);
        return new UsbReaderWithoutVendorSdk(device, reader);
    }
}

/// <summary>
/// 벤더 SDK 가 붙기 전 단계의 리더: USB 권한 요청까지 수행하고, 캡처는 지원하지 않는다고 응답한다.
/// 실제 기기에서 "스캐너 인식 → 권한 팝업 → 연결" 흐름을 먼저 검증하는 용도.
/// </summary>
internal sealed class UsbReaderWithoutVendorSdk(UsbDevice device, ReaderInfo info) : IFingerprintReader
{
    private ReaderState _state = ReaderState.Disconnected;

    public ReaderInfo Info { get; } = info;

    public ReaderState State => _state;

    public event EventHandler<ReaderStateChangedEventArgs>? StateChanged;

    public async Task<bool> ConnectAsync(CancellationToken cancellationToken = default)
    {
        SetState(ReaderState.Connecting);
        var granted = await UsbHelper.RequestPermissionAsync(device, cancellationToken);
        if (!granted)
        {
            SetState(ReaderState.Error, "USB permission denied");
            return false;
        }

        SetState(ReaderState.Error, "Vendor SDK adapter is not installed yet");
        return false;
    }

    public Task DisconnectAsync()
    {
        SetState(ReaderState.Disconnected);
        return Task.CompletedTask;
    }

    public Task<CaptureResult> CaptureAsync(CaptureOptions options, CancellationToken cancellationToken = default)
        => Task.FromResult(CaptureResult.Fail(CaptureStatus.DeviceError, "Vendor SDK adapter is not installed yet"));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void SetState(ReaderState next, string? message = null)
    {
        var previous = _state;
        _state = next;
        StateChanged?.Invoke(this, new ReaderStateChangedEventArgs(previous, next, message));
    }
}

internal static class UsbHelper
{
    private const string PermissionAction = "com.seau.spc.USB_PERMISSION";

    public static UsbManager? Manager =>
        global::Android.App.Application.Context.GetSystemService(Context.UsbService) as UsbManager;

    public static string ReaderId(UsbDevice d) => $"usb:{d.VendorId:X4}:{d.ProductId:X4}:{d.DeviceName}";

    /// <summary>USB 장치 접근 권한 요청. 이미 있으면 바로 true. 사용자가 시스템 팝업에서 허용/거부한 결과를 기다린다.</summary>
    public static async Task<bool> RequestPermissionAsync(UsbDevice device, CancellationToken cancellationToken)
    {
        var manager = Manager;
        if (manager is null)
        {
            return false;
        }

        if (manager.HasPermission(device))
        {
            return true;
        }

        var context = global::Android.App.Application.Context;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = new PermissionReceiver(device.DeviceName, tcs);
        var filter = new IntentFilter(PermissionAction);

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            context.RegisterReceiver(receiver, filter, ReceiverFlags.NotExported);
        }
        else
        {
            context.RegisterReceiver(receiver, filter);
        }

        try
        {
            // Android 14+: mutable PendingIntent 는 명시적(패키지 지정) Intent 여야 한다.
            var intent = new Intent(PermissionAction).SetPackage(context.PackageName);
            var flags = OperatingSystem.IsAndroidVersionAtLeast(31) ? PendingIntentFlags.Mutable : 0;
            var pending = PendingIntent.GetBroadcast(context, 0, intent, flags);
            manager.RequestPermission(device, pending);

            using var registration = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            return await tcs.Task;
        }
        finally
        {
            context.UnregisterReceiver(receiver);
        }
    }

    private sealed class PermissionReceiver(string? deviceName, TaskCompletionSource<bool> tcs) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action != PermissionAction)
            {
                return;
            }

            var device = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? intent.GetParcelableExtra(UsbManager.ExtraDevice, Java.Lang.Class.FromType(typeof(UsbDevice))) as UsbDevice
#pragma warning disable CA1422 // API 33 미만 경로
                : intent.GetParcelableExtra(UsbManager.ExtraDevice) as UsbDevice;
#pragma warning restore CA1422

            if (device is not null && device.DeviceName != deviceName)
            {
                return;
            }

            tcs.TrySetResult(intent.GetBooleanExtra(UsbManager.ExtraPermissionGranted, false));
        }
    }
}
