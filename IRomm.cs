using Playnite.SDK;
using RomM.Games;

namespace RomM
{
	internal interface IRomM
	{
		ILogger Logger { get; }
		IPlayniteAPI Playnite { get; }
		Settings.SettingsViewModel Settings { get; }
		RomMSaveManager RomMSaveManager { get; }
		string GetPluginUserDataPath();
	}
}