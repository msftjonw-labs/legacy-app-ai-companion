using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AI.Foundry.Local;
using Microsoft.Extensions.Logging.Abstractions;

namespace LegacyAI.Service;

public static class FoundryProvisioner
{
    public static async Task PrepareAsync()
    {
        const string cache = @"C:\models";
        Directory.CreateDirectory(Path.Combine(cache, "Microsoft"));
        await FoundryLocalManager.CreateAsync(
            new Configuration { AppName = "legacyai-image-build", ModelCacheDir = cache }, NullLogger.Instance);
        using var manager = FoundryLocalManager.Instance;
        var catalog = await manager.GetCatalogAsync();
        var family = await catalog.GetModelAsync("phi-4-mini")
            ?? throw new InvalidOperationException("The official catalog did not contain Phi-4-mini.");
        var model = family.Variants.Single(v => v.Id == "Phi-4-mini-instruct-generic-cpu:5");
        var last = -1;
        await model.DownloadAsync(progress =>
        {
            var step = (int)progress / 10;
            if (step != last) { Console.WriteLine($"Official Phi CPU download: {progress:F0}%"); last = step; }
        });
        LimitContext(Path.Combine(cache, "Microsoft", "Phi-4-mini-instruct-generic-cpu-5", "v5"));
    }

    public static void LimitContext(string modelPath)
    {
        var file = Path.Combine(modelPath, "genai_config.json");
        var config = JsonNode.Parse(File.ReadAllText(file)) ?? throw new InvalidDataException("Empty model configuration.");
        var model = config["model"] ?? throw new InvalidDataException("Missing model configuration.");
        var search = config["search"] ?? throw new InvalidDataException("Missing generation configuration.");
        model["context_length"] = 4096;
        search["max_length"] = 4096;
        File.WriteAllText(file, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("Baked model configured for a four-thousand-token context; weights unchanged.");
    }
}
