using System.Text.Json;

namespace Saadi;

internal static class StateFile
{
    public static T[] Read<T>(string path)
    {
        if (!File.Exists(path)) return [];
        using var input = File.OpenRead(path);
        return JsonSerializer.Deserialize<T[]>(input, Data.Json)
            ?? throw new InvalidOperationException("A Saadi state file could not be loaded.");
    }

    public static void Write<T>(string path, IEnumerable<T> state)
    {
        var temp = $"{path}.tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, state, Data.Json);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
