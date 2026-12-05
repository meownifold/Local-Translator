namespace LocalTranslator.PortableAssets;

/// <summary>Describes the portable assets relative to the application directory.</summary>
public sealed class PortableAssetLayout
{
    public const string DefaultModelRelativePath = "models/Hy-MT3-7B-Q8_0.gguf";
    public const string LightweightModelRelativePath = "models/Hy-MT3-1.8B-Q4_K_M.gguf";
    public const string DefaultRuntimeRelativePath = "runtime/llama.cpp";

    public string RootPath { get; }
    public string ModelPath { get; }
    public string LightweightModelPath { get; }
    public string RuntimePath { get; }
    public bool ModelAvailable { get; }
    public bool RuntimeAvailable { get; }

    private PortableAssetLayout(string rootPath, string modelPath, string lightweightModelPath, string runtimePath)
    {
        RootPath = rootPath;
        ModelPath = modelPath;
        LightweightModelPath = lightweightModelPath;
        RuntimePath = runtimePath;
        ModelAvailable = File.Exists(modelPath);
        RuntimeAvailable = File.Exists(Path.Combine(runtimePath, "llama-server.exe"));
    }

    public static PortableAssetLayout Discover(string applicationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);

        var root = Path.GetFullPath(applicationDirectory);
        return new PortableAssetLayout(
            root,
            Path.Combine(root, DefaultModelRelativePath.Replace('/', Path.DirectorySeparatorChar)),
            Path.Combine(root, LightweightModelRelativePath.Replace('/', Path.DirectorySeparatorChar)),
            Path.Combine(root, DefaultRuntimeRelativePath.Replace('/', Path.DirectorySeparatorChar)));
    }
}
