using System;
using CommandSystem;
using LabApi.Features.Wrappers;

namespace SurfaceJukebox;

[CommandHandler(typeof(RemoteAdminCommandHandler))]
public sealed class JukeboxRescanCommand : ICommand
{
    public string Command => "jukeboxrescan";
    public string[] Aliases => Array.Empty<string>();
    public string Description => "重新扫描所有点歌台的曲库。";

    public bool Execute(ArraySegment<string> arguments, ICommandSender sender, out string response)
    {
        var player = Player.Get(sender);
        if (!(sender is ServerConsoleSender) && !(player?.RemoteAdminAccess == true && player.HasPermission(PlayerPermissions.Broadcasting)))
        {
            response = "你没有权限刷新曲库。";
            return false;
        }

        var library = SurfaceJukeboxPlugin.Library;
        if (library == null)
        {
            response = "点歌台尚未启用。";
            return false;
        }

        bool started = library.BeginScan();
        response = started ? "正在刷新所有点歌台的曲库。" : "曲库正在扫描中，请稍候。";
        return started;
    }
}
