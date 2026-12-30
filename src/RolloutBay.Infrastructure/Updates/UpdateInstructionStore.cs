using System.Text.Json;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Ipc;

namespace RolloutBay.Infrastructure.Updates;

public static class UpdateInstructionStore
{
    private const int MaxFileBytes = 512 * 1024;

    /// <summary>A missing, damaged or invalid file means that nothing happens by itself.</summary>
    public static UpdateInstruction Load(string filePath)
    {
        try
        {
            var file = new FileInfo(filePath);
            return file.Exists && file.Length <= MaxFileBytes
                && JsonSerializer.Deserialize<UpdateInstruction>(File.ReadAllText(filePath), IpcJson.Options) is { IsValid: true } instruction
                    ? instruction
                    : UpdateInstruction.None;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return UpdateInstruction.None;
        }
    }

    public static bool TrySave(string filePath, UpdateInstruction instruction)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            File.WriteAllText(filePath, JsonSerializer.Serialize(instruction, IpcJson.Options));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
