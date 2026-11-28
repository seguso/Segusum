using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Seg;

/// <summary>
/// Authoritative room-to-graphics associations for an opted-in world.
/// The JSON lives at the application content root (beside the map).
/// It is also consumed by authoring tools, without loading gameplay code.
/// </summary>
public sealed class RoomAssetCatalog
{
    private readonly Dictionary<string, string?> _rooms;

    public string? MapFile { get; }
    public string GraphicsRoot { get; }
    public string WebGraphicsRoot => GraphicsRoot["wwwroot/".Length..];
    public IReadOnlyDictionary<string, string?> Rooms => _rooms;

    private RoomAssetCatalog(string? mapFile, string graphicsRoot, Dictionary<string, string?> rooms)
    {
        MapFile = mapFile;
        GraphicsRoot = graphicsRoot;
        _rooms = rooms;
    }

    public static RoomAssetCatalog Load(string filePath)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(filePath));
            var root = document.RootElement;
            string graphicsRoot = RelativePath(root.GetProperty("graphicsRoot").GetString(), "graphicsRoot");
            if (!graphicsRoot.StartsWith("wwwroot/", StringComparison.Ordinal))
                throw new InvalidDataException("graphicsRoot must begin with wwwroot/.");

            string? mapFile = null;
            if (root.TryGetProperty("mapFile", out var map) && map.ValueKind != JsonValueKind.Null)
                mapFile = RelativePath(map.GetString(), "mapFile");

            var rooms = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var room in root.GetProperty("rooms").EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(room.Name))
                    throw new InvalidDataException("Empty room ID.");
                var folder = room.Value.GetProperty("assetFolderName");
                string? value = folder.ValueKind == JsonValueKind.Null
                    ? null : RelativePath(folder.GetString(), $"rooms.{room.Name}.assetFolderName");
                if (!rooms.TryAdd(room.Name, value))
                    throw new InvalidDataException($"Duplicate room ID '{room.Name}'.");
            }

            return new RoomAssetCatalog(mapFile, graphicsRoot, rooms);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new InvalidDataException($"Invalid room asset catalog '{filePath}': {ex.Message}", ex);
        }
    }

    public string? GetAssetFolder(string roomId)
    {
        if (!_rooms.TryGetValue(roomId, out var folder))
            throw new InvalidOperationException($"Room '{roomId}' is missing from the room asset catalog. Add an entry with assetFolderName (null if there are no graphics).");
        return folder;
    }

    private static string RelativePath(string? value, string field)
    {
        string normalized = (value ?? "").Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Contains(':') ||
            normalized.Split('/').Any(part => string.IsNullOrWhiteSpace(part) || part == "." || part == ".."))
            throw new InvalidDataException($"'{field}' must be a non-empty relative path without traversal.");
        return normalized;
    }
}
