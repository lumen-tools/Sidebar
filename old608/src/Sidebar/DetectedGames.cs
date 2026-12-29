using System.IO.MemoryMappedFiles;

namespace Sidebar;

/// <summary>
/// The programs that are games according to Sidebar's LT MangoHud: it counts the frames of every program through Windows
/// and writes the games down four times a second (sidebar_games in lt_app.cpp, rules in game_detect.h).
/// </summary>
internal static class DetectedGames
{
    /// <summary>Their process ids; null while frames are not counted.</summary>
    public static HashSet<uint>? Read()
    {
        try
        {
            using var map = MemoryMappedFile.OpenExisting("Local\\SidebarGames", MemoryMappedFileRights.Read);
            using var view = map.CreateViewAccessor(0, 24 + 64 * 4, MemoryMappedFileAccess.Read);
            if (view.ReadUInt32(0) != 0x53474D31 || view.ReadUInt32(4) == 0) return null;
            if (Environment.TickCount64 - view.ReadInt64(8) > 3000) return null; // the engine hangs or has ended
            var games = new HashSet<uint>();
            var count = Math.Min(view.ReadUInt32(16), 64);
            for (var i = 0; i < count; i++) games.Add(view.ReadUInt32(20 + i * 4));
            return games;
        }
        catch { return null; } // the engine does not run
    }
}
