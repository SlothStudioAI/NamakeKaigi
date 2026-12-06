using System.IO;
using System.Text.Json;
using NamakeKaigi.ViewModels;

namespace NamakeKaigi.Services;

/// <summary>終了時に開いていた人間用会議室タブの状態。</summary>
/// <param name="FolderPaths">開いていた会議フォルダのパス一覧(左から順)</param>
/// <param name="SelectedIndex">選択中だったタブのインデックス(0始まり)</param>
public sealed record OpenRoomsState(IReadOnlyList<string> FolderPaths, int SelectedIndex = 0);

/// <summary>アプリ終了時に開いていた会議室タブ一覧を保存し、次回起動時に復元する。</summary>
public static class OpenRoomsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>保存ファイルからタブ一覧を読み込む(なければ空)。</summary>
    /// <param name="path">open_rooms.json のパス</param>
    public static OpenRoomsState Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new OpenRoomsState(Array.Empty<string>(), 0);
        try
        {
            var json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<OpenRoomsState>(json, JsonOptions);
            return loaded is null
                ? new OpenRoomsState(Array.Empty<string>(), 0)
                : loaded with { FolderPaths = loaded.FolderPaths ?? Array.Empty<string>() };
        }
        catch
        {
            return new OpenRoomsState(Array.Empty<string>(), 0);
        }
    }

    /// <summary>現在のタブ一覧をファイルへ保存する。</summary>
    /// <param name="path">open_rooms.json のパス</param>
    /// <param name="state">保存する状態</param>
    public static void Save(string path, OpenRoomsState state)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var json = JsonSerializer.Serialize(state, JsonOptions);
        if (File.Exists(path) && string.Equals(File.ReadAllText(path), json, StringComparison.Ordinal))
            return;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, json);
    }

    /// <summary>現在開いている人間用タブから、次回復元すべき状態を取り出す。</summary>
    /// <param name="rooms">会議室一覧</param>
    public static OpenRoomsState Capture(MeetingRooms rooms)
    {
        var folders = new List<string>();
        var selectedIndex = 0;

        foreach (var room in rooms.TabItems)
        {
            if ((!room.HasConversationStarted && !room.HasHandoverPreview) || string.IsNullOrWhiteSpace(room.LogPath)) continue;
            var folder = Path.GetDirectoryName(room.LogPath);
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) continue;
            if (ReferenceEquals(room, rooms.Current))
                selectedIndex = folders.Count;
            folders.Add(folder);
        }

        return new OpenRoomsState(folders, selectedIndex);
    }

    /// <summary>保存されていたタブ一覧を会議室へ復元し、見つからずスキップしたフォルダ一覧を返す。</summary>
    /// <param name="rooms">起動直後の会議室一覧</param>
    /// <param name="state">保存されていた状態</param>
    /// <returns>見つからずスキップしたフォルダパスの一覧</returns>
    public static IReadOnlyList<string> Restore(MeetingRooms rooms, OpenRoomsState state)
    {
        var skippedFolders = new List<string>();
        var validFolders = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var f in state.FolderPaths)
        {
            if (string.IsNullOrWhiteSpace(f) || !seen.Add(f)) continue;
            if (Directory.Exists(f) && File.Exists(Path.Combine(f, MeetingStore.StateFileName)))
                validFolders.Add(f);
            else
                skippedFolders.Add(f);
        }

        if (validFolders.Count == 0) return skippedFolders;

        var selectedFolder = state.SelectedIndex >= 0 && state.SelectedIndex < state.FolderPaths.Count
            ? state.FolderPaths[state.SelectedIndex]
            : null;

        var opened = 0;
        foreach (var folder in validFolders)
        {
            if (opened == 0)
            {
                rooms.Current.OpenPastMeeting(folder);
                opened++;
            }
            else
            {
                if (!rooms.CanAddRoom)
                {
                    skippedFolders.Add(folder);
                    continue;
                }
                rooms.AddRoom();
                rooms.Current.OpenPastMeeting(folder);
                opened++;
            }
        }

        if (rooms.TabItems.Count > 0)
        {
            MainViewModel? target = null;
            if (!string.IsNullOrWhiteSpace(selectedFolder))
            {
                var normalized = Path.GetFullPath(selectedFolder.TrimEnd('\\', '/'));
                target = rooms.TabItems.FirstOrDefault(r =>
                {
                    if (string.IsNullOrWhiteSpace(r.LogPath)) return false;
                    var dir = Path.GetDirectoryName(r.LogPath);
                    return !string.IsNullOrWhiteSpace(dir)
                        && string.Equals(Path.GetFullPath(dir.TrimEnd('\\', '/')), normalized, StringComparison.OrdinalIgnoreCase);
                });
            }
            rooms.Select(target ?? rooms.TabItems[0]);
        }

        return skippedFolders;
    }
}
