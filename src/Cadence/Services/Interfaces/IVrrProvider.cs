namespace Cadence.Services.Interfaces;

public enum GpuVrrVendor : uint
{
    None = 0,
    Nvidia = 1,
    Amd = 2,
    Intel = 3
}

public interface IVrrProvider : IDisposable
{
    GpuVrrVendor Vendor { get; }
    string ProviderSummary { get; }
    bool IsSupported { get; }
    bool IsVrrEnabled();
    bool TrySetVrrEnabled(bool enabled);
}

public sealed class NoOpVrrProvider : IVrrProvider
{
    public GpuVrrVendor Vendor => GpuVrrVendor.None;
    public string ProviderSummary => "Hardware VRR unavailable";
    public bool IsSupported => false;
    public bool IsVrrEnabled() => false;
    public bool TrySetVrrEnabled(bool enabled) => false;
    public void Dispose() { }
}
