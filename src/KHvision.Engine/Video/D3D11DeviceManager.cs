using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace KHvision.Engine.Video;

/// <summary>
/// Gestisce la creazione e il rilascio deterministico del device Direct3D 11 e della factory DXGI.
/// Usa accelerazione GPU hardware con fallback sicuro a WARP in assenza di GPU compatibile.
/// </summary>
public sealed class D3D11DeviceManager : IDisposable
{
    private static readonly FeatureLevel[] PreferredFeatureLevels =
    [
        FeatureLevel.Level_11_1,
        FeatureLevel.Level_11_0,
        FeatureLevel.Level_10_1,
        FeatureLevel.Level_10_0
    ];

    private bool _disposed;

    public D3D11DeviceManager()
    {
        DxgiFactory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();

        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        bool hardware = false;

        // 1. Tentativo hardware GPU (BgraSupport richiesto per interoperabilità DXGI/UI)
        var hr = D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            PreferredFeatureLevels,
            out device,
            out context);

        if (hr.Success && device is not null && context is not null)
        {
            hardware = true;
        }
        else
        {
            device?.Dispose();
            context?.Dispose();

            // 2. Fallback sicuro a WARP (Microsoft Basic Render Driver)
            hr = D3D11.D3D11CreateDevice(
                null,
                DriverType.Warp,
                DeviceCreationFlags.BgraSupport,
                PreferredFeatureLevels,
                out device,
                out context);

            hr.CheckError();
        }

        Device = device!;
        Context = context!;

        // Abilita la protezione multithread D3D11 richiesta da Windows.Graphics.Capture (CreateFreeThreaded)
        // per condividere in sicurezza lo stesso ID3D11Device tra WGC e il compositor 60fps.
        using (var multithread = Context.QueryInterfaceOrNull<ID3D11Multithread>())
        {
            multithread?.SetMultithreadProtected(true);
        }

        IsHardwareAccelerated = hardware;
        GpuAdapterName = QueryAdapterName(Device);
    }

    public IDXGIFactory2 DxgiFactory { get; }
    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public string GpuAdapterName { get; }
    public bool IsHardwareAccelerated { get; }

    private static string QueryAdapterName(ID3D11Device device)
    {
        try
        {
            using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            string name = adapter.Description.Description.Trim('\0', ' ');
            return string.IsNullOrWhiteSpace(name) ? "Direct3D 11 Adapter" : name;
        }
        catch
        {
            return "Direct3D 11 Adapter";
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Context.ClearState();
        Context.Flush();
        Context.Dispose();
        Device.Dispose();
        DxgiFactory.Dispose();
    }
}
