module sundex_bindless;

[[vk::binding(0, 1)]]
public Texture2D sxTextures[];

[[vk::binding(1, 1)]]
public TextureCube sxCubes[];

[[vk::binding(2, 1)]]
public SamplerState sxSamplers[];

[[vk::binding(3, 1)]]
public RWTexture2D<float4> sxStorageImages[];
