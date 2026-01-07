using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using System.IO;
using System.Threading.Tasks;
using System.Threading;
using System.Windows;

namespace RomM.Games
{
    internal class RomMUninstallController : UninstallController
    {
        private readonly IRomM _romM;
        protected CancellationTokenSource _watcherToken;

        internal RomMUninstallController(Game game, IRomM romM) : base(game)
        {
            Name = "Uninstall";
            _romM = romM;
        }

        public override void Dispose()
        {
            _watcherToken?.Cancel();
            base.Dispose();
        }

        public override void Uninstall(UninstallActionArgs args)
        {
            if (new DirectoryInfo(Game.InstallDirectory).Exists)
            {
                Directory.Delete(Game.InstallDirectory, true);

                //Sync saves

                _watcherToken = new CancellationTokenSource();

                Task.Run(async () =>
                {
                    await _romM.RomMSaveManager.SyncAndUninstallSaveAsync(Game, _watcherToken.Token, true);
                });
            }
            else
            {
                _romM.Playnite.Dialogs.ShowMessage($"\"{Game.Name}\" folder could not be found. Marking as uninstalled.", "Game not found", MessageBoxButton.OK);
            }
            Game.Roms.Clear();
            InvokeOnUninstalled(new GameUninstalledEventArgs());
        }
    }
}
