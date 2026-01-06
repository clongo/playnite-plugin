using Newtonsoft.Json.Linq;
using Newtonsoft.Json;
using Playnite.SDK;
using Playnite.SDK.Models;
using RomM.Models.RomM.Rom;
using System;
using System.Collections.Generic;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Policy;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Specialized;
using RomM.Settings;

namespace RomM.Games
{
    public class RomMSaveManager
    {
        public static readonly string tsyncFileExtension = "tsync";
        public static readonly string tsyncDateFormat = "[yyyy-MM-dd hh-mm-ss-fff]";
        private IPlayniteAPI PlayniteApi { get; }
        private SettingsViewModel Settings { get; }
        private ILogger Logger { get; }

        public RomMSaveManager(IPlayniteAPI playnite, SettingsViewModel settings, ILogger logger) {
            PlayniteApi = playnite;
            Settings = settings;
            Logger = logger;
        }


        // Sync
        // 1. if there is an existing save file
        // 2. If there is no existing file, Download
        public async Task<bool> SyncSavesAsync(Game game, CancellationToken token)
        {
            try
            {
                var gameInfo = game.GetRomMGameInfo();
                // Sync saves for game
                Logger.Debug("SyncSavesAsync");
                var saveDir = gameInfo.Mapping.SavesFolderResolved ??
                    throw new Exception("Mapped emulator save folder is not configured.");

                if (PlayniteApi.ApplicationInfo.IsPortable)
                {
                    saveDir = saveDir.Replace(PlayniteApi.Paths.ApplicationPath, ExpandableVariables.PlayniteDirectory);
                }

                //create the dir if it doesn't exist yet
                Directory.CreateDirectory(saveDir);
                Logger.Debug("CreateDirectory done");

                var gameName = Path.GetFileNameWithoutExtension(gameInfo.FileName);
                Logger.Debug("Game: " + gameName);
                var fileMatches = GetLocalSaveFiles(gameInfo.Mapping.SavesFolderResolved, gameName);
                Logger.Debug("Matches: " + fileMatches.Length);
                if (fileMatches.Length > 0)
                {
                    return await UploadSaveAsync(gameInfo, token);
                }
                else
                {
                    return await DownloadSaveAsync(gameInfo, saveDir, token);
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "SyncSavesError");
                return false;
            }
        }

        private string[] GetLocalSaveFiles(string saveFolder, string gameName)
        {
            // look for files in save folder matching the filename with no ext
            var rootSaveDir = PlayniteApi.Paths.IsPortable
                ? saveFolder.Replace(PlayniteApi.Paths.ApplicationPath, ExpandableVariables.PlayniteDirectory)
                : saveFolder;
            return Directory.GetFiles(rootSaveDir, $"{gameName}.*");
        }

        // Download 
        // 1. Download most recent save from RomM
        // 2. Create a text file with {GameName}.tsync
        //  2.1 func_GetSaveTimestamp(romMSaveFileName) Extract the timestamp from the save filename or pull from the "updated_at" property if missing
        //  2.2 Contents of the file will be the timestamp from the save in the format [yyyy-MM-dd hh-mm-ss-fff]
        // 3. Download save as {GameName}.ext to configured saves folder, overwrite if exists
        // 4. Append the filesystem Date Modified timestamp to the tsync file
        private async Task<bool> DownloadSaveAsync(RomMGameInfo gameInfo, string saveDir, CancellationToken token)
        {
            Logger.Debug("DownloadSaveAsync");
            // Download saves for game

            // Make the request and get the response

            NameValueCollection queryParams = new NameValueCollection
            {
                { "rom_id", gameInfo.RomMId.ToString() }
            };
            string url = $"{Settings.RomMHost}/api/saves";
            HttpResponseMessage response = RomM.GetAsyncWithParams(url, queryParams).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();

            Logger.Debug($"Parsing response for rom {gameInfo.RomMId} saves.");

            // Assuming the response is in JSON format
            Stream body = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            List<RomMSave> saves;
            using (StreamReader reader = new StreamReader(body))
            using (JsonTextReader jsonReader = new JsonTextReader(reader))
            {
                var json = reader.ReadToEnd();
                Logger.Debug(json);
                var jsonResponse = JArray.Parse(json);
                saves = jsonResponse.ToObject<List<RomMSave>>();
            }
            if (saves != null && saves.Any())
            {
                var latestSave = saves.OrderByDescending(s => s.UpdatedAt).FirstOrDefault();
                var newSaveFileName = $"{Path.GetFileNameWithoutExtension(gameInfo.FileName)}.{latestSave.FileExtension}";
                var newTsyncFileName = $"{Path.GetFileNameWithoutExtension(gameInfo.FileName)}.{tsyncFileExtension}";

                //use download path to get the file
                // Fetch file from content endpoint
                HttpResponseMessage fileResponse = await RomM.GetAsync($"{Settings.RomMHost}{latestSave.DownloadPath}", HttpCompletionOption.ResponseHeadersRead);
                fileResponse.EnsureSuccessStatusCode();

                var savePath = Path.Combine(saveDir, newSaveFileName);
                Logger.Debug($"Downloading {newSaveFileName} to {savePath}...");

                // Stream the file directly to disk
                using (var fileStream = new FileStream(savePath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true))
                using (var httpStream = await fileResponse.Content.ReadAsStreamAsync())
                {
                    byte[] buffer = new byte[65536];
                    int bytesRead;

                    while ((bytesRead = await httpStream.ReadAsync(buffer, 0, buffer.Length, token)) > 0)
                    {
                        await fileStream.WriteAsync(buffer, 0, bytesRead, token);
                    }
                }

                Logger.Debug($"Download of {newSaveFileName} complete.");

                //create tsync file
                var fileContents = new StringBuilder();
                fileContents.AppendLine(latestSave.UpdatedAt.ToUniversalTime().ToString(tsyncDateFormat));
                fileContents.AppendLine(File.GetLastWriteTimeUtc(savePath).ToString(tsyncDateFormat));
                var tsyncPath = Path.Combine(saveDir, newTsyncFileName);

                File.AppendAllText(tsyncPath, fileContents.ToString());

                return true;
            }
            return false;
        }

        // Upload
        // 1. Read the tsync file
        // 2. Get the save current Date Modified timestamp
        // 3. Compare the values to determine if the current save has been updated and needs to be uploaded
        // 4. Pull the saves metadata for the RomM
        // 5. Get the latest save from the RomM data using "updated_at"
        // 6. call func_GetSaveTimestamp(romMSaveFileName) on the latest save
        // 7. Check if the timestamp matches the tsync
        //  7.1 TBD Warn user the most recent server save file was not synced,
        //      [tsync mismatch] A new save file was created after the last sync was completed.
        //      Continuing with sync could result in lost save data.
        //      Local Sync:  [tsync yyyy-MM-dd hh-mm-ss-fff]
        //      Server Save: [srver yyyy-MM-dd hh-mm-ss-fff]
        //      New Save:    [curmd yyyy-MM-dd hh-mm-ss-fff]
        //      
        //      Continue?                          Yes.  No.
        //
        // 8. Check current Date Modified UTC is > the latest server save
        //  8.1 TBD Warn user the server has a more recent save
        //      [save outdated] A more recent save file exists on the server.
        //      Continuing with sync could result in lost save data.
        //      Server Save: [srver yyyy-MM-dd hh-mm-ss-fff]
        //      New Save:    [curmd yyyy-MM-dd hh-mm-ss-fff]
        //      
        //      Continue?                          Yes.  No.
        // 9. Continue with upload process
        //  9.1 Generate the new save filename {GameName} [yyyy-MM-dd hh-mm-ss-fff].ext
        //  9.2 POST the new save for the rom
        //  9.3 If not successful, throw error
        //  9.4 Update the tsync file with the same [yyyy-MM-dd hh-mm-ss-fff] as the file name for both values
        private async Task<bool> UploadSaveAsync(RomMGameInfo gameInfo, CancellationToken token)
        {
            // Upload saves for game
            var saveDir = gameInfo.Mapping.SavesFolderResolved ??
                throw new Exception("Mapped emulator save folder is not configured.");

            return false;
        }

        // Delete
        // 1. Sync game saves
        // 2. Delete the local save files on uninstall
        public async Task<bool> SyncAndUninstallSaveAsync(Game game, CancellationToken token)
        {
            // Sync saves for game
            return await SyncSavesAsync(game, token);

            // Delete local save files
        }
    }
}
