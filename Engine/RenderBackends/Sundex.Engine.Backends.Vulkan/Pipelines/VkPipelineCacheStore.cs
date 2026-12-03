using OpenTK.Graphics.Vulkan;
using Serilog;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe class VkPipelineCacheStore : IDisposable
{
    private readonly VkDevice _device;
    private readonly ILogger _logger;
    private readonly string _cachePath;
    private VkPipelineCache _cache;

    public VkPipelineCache Handle => _cache;

    public VkPipelineCacheStore(VkGraphicsDevice vk, ILogger logger)
    {
        _device = vk.Device;
        _logger = logger;
        var cacheRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Sundex", "Cache", "vulkan");
        _cachePath = Path.Combine(cacheRoot, $"{vk.VendorId:X4}-{vk.DeviceId:X4}-{vk.DriverVersion:X8}.bin");

        byte[]? initial = null;
        if (File.Exists(_cachePath))
        {
            try
            {
                initial = File.ReadAllBytes(_cachePath);
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Failed to read Vulkan pipeline cache at {Path}", _cachePath);
            }
        }

        fixed (byte* pInitial = initial)
        fixed (VkPipelineCache* pCache = &_cache)
        {
            var info = new VkPipelineCacheCreateInfo
            {
                sType = VkStructureType.StructureTypePipelineCacheCreateInfo,
                initialDataSize = initial is not null ? (nuint)initial.Length : 0,
                pInitialData = initial is not null ? pInitial : null
            };
            VkGraphicsDevice.Check(Vk.CreatePipelineCache(_device, &info, null, pCache), "vkCreatePipelineCache");
        }
    }

    public void Save()
    {
        if (_cache == VkPipelineCache.Zero) return;
        try
        {
            nuint size = 0;
            if (Vk.GetPipelineCacheData(_device, _cache, &size, null) != VkResult.Success || size == 0)
                return;

            var bytes = new byte[(int)size];
            fixed (byte* pData = bytes)
            {
                if (Vk.GetPipelineCacheData(_device, _cache, &size, pData) != VkResult.Success)
                    return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            File.WriteAllBytes(_cachePath, bytes);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Failed to save Vulkan pipeline cache at {Path}", _cachePath);
        }
    }

    public void Dispose()
    {
        Save();
        if (_cache == VkPipelineCache.Zero) return;
        Vk.DestroyPipelineCache(_device, _cache, null);
        _cache = VkPipelineCache.Zero;
    }
}
