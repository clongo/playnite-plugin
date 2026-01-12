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
using System.Text.RegularExpressions;
using System.Globalization;
using System.Security.Cryptography;
using SharpCompress.Common;

namespace RomM.Games
{
    /// <summary>
    /// Handles rom save file sync from configured RomM server.
    /// Currently only handles single save file formats
    /// TODO handle multifile/folder saves
    /// TODO handle states
    /// </summary>
    public class RomMSaveManager
    {
        public static readonly string tsyncFileExtension = ".rommtsync";
        public static readonly string tsyncDateFormat = "[yyyy-MM-dd HH-mm-ss-fff]";
        public static readonly string realTimeClockFileExtension = ".rtc";
        private IPlayniteAPI PlayniteApi { get; }
        private SettingsViewModel Settings { get; }
        private ILogger Logger { get; }

        public RomMSaveManager(IPlayniteAPI playnite, SettingsViewModel settings, ILogger logger)
        {
            PlayniteApi = playnite;
            Settings = settings;
            Logger = logger;
        }


        // Sync
        // 1. if there is an existing save file
        // 2. If there is no existing file, Download
        public async Task<bool> SyncSavesAsync(Game game, CancellationToken token)
        {
            return await SyncAndUninstallSaveAsync(game, token, false);
        }

        public async Task<bool> SyncAndUninstallSaveAsync(Game game, CancellationToken token, bool delete)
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
                    var success = await UploadSaveAsync(gameInfo, fileMatches, saveDir, token);

                    if (success && delete)
                    {
                        foreach (var file in fileMatches)
                        {
                            File.Delete(file);
                        }
                    }

                    return success;
                }
                else if (!delete)
                {
                    return await DownloadSaveAsync(gameInfo, saveDir, token);
                }

                return true;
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

            List<RomMSave> saves = GetRomMSaves(gameInfo);
            if (saves != null && saves.Any())
            {
                var latestSave = saves.OrderByDescending(s => s.UpdatedAt).FirstOrDefault();
                var newSaveFileName = $"{Path.GetFileNameWithoutExtension(gameInfo.FileName)}.{latestSave.FileExtension}";
                var newTsyncFileName = $"{Path.GetFileNameWithoutExtension(gameInfo.FileName)}{tsyncFileExtension}";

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
                var tsyncPath = Path.Combine(saveDir, newTsyncFileName);

                WriteTsync(tsyncPath, File.GetLastWriteTimeUtc(savePath), latestSave);

                return true;
            }
            return false;
        }

        private List<RomMSave> GetRomMSaves(RomMGameInfo gameInfo)
        {
            // Make the request and get the response

            NameValueCollection queryParams = new NameValueCollection
            {
                { "rom_id", gameInfo.RomMId.ToString() }
            };
            string url = $"{Settings.RomMHost}/api/saves";
            HttpResponseMessage response = RomM.GetAsyncWithParams(url, queryParams).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            Logger.Debug($"Parsing response for rom {gameInfo.RomMId} saves.");
            var saves = ParseSaveListResponse(response);

            //filter saves to the specific emulator core to avoid issues with cross emulator play sessions
            return saves.Where(s => s.Emulator == gameInfo.Mapping.EmulatorProfile.Name.ToLower()).ToList();
        }

        private RomMSave GetRomMSave(int saveId)
        {
            // Make the request and get the response
            string url = $"{Settings.RomMHost}/api/saves/{saveId}";
            HttpResponseMessage response = RomM.GetAsync(url).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            Logger.Debug($"Parsing response for save {saveId}.");
            return ParseSaveResponse(response);
        }

        private List<RomMSave> ParseSaveListResponse(HttpResponseMessage response)
        {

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

            return saves;
        }

        private RomMSave ParseSaveResponse(HttpResponseMessage response)
        {

            // Assuming the response is in JSON format
            Stream body = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            RomMSave save;
            using (StreamReader reader = new StreamReader(body))
            using (JsonTextReader jsonReader = new JsonTextReader(reader))
            {
                var json = reader.ReadToEnd();
                Logger.Debug(json);
                var jsonResponse = JObject.Parse(json);
                save = jsonResponse.ToObject<RomMSave>();
            }

            return save;
        }

        public DateTime GetRomMSaveDate(RomMSave romMSave)
        {
            // check the filename for a timestamp https://regex101.com/r/AyBRoz/2
            //var match = Regex.Match(romMSave.FileNameNoExt, @"^[^\[]*(?<timestamp>\[\d{4}-\d{2}-\d{2} \d{2}-\d{2}-\d{2}-\d{3}\])$", RegexOptions.Compiled);
            //if (match.Success)
            //{
            //    var timestamp = match.Groups[1].Value;
            //    return ParseTsyncFormat(timestamp);
            //}

            return romMSave.UpdatedAt.ToUniversalTime();
        }

        public DateTime ParseTsyncFormat(string timestamp)
        {
            return DateTime.SpecifyKind(DateTimeOffset.ParseExact(timestamp, tsyncDateFormat, CultureInfo.GetCultureInfo("en-US").DateTimeFormat).DateTime, DateTimeKind.Utc);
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
        //      Synced Server Save:  [tsync yyyy-MM-dd hh-mm-ss-fff]
        //      New Server Save: [srver yyyy-MM-dd hh-mm-ss-fff]
        //      New Local Save:    [curmd yyyy-MM-dd hh-mm-ss-fff]
        //      
        //      Continue?                          Yes.  No.
        //
        // 8. Check current Date Modified UTC is > the latest server save
        //  8.1 TBD Warn user the server has a more recent save
        //      [save outdated] A more recent save file exists on the server.
        //      Continuing with sync could result in lost save data.
        //      New Server Save: [srver yyyy-MM-dd hh-mm-ss-fff]
        //      New Local Save:    [curmd yyyy-MM-dd hh-mm-ss-fff]
        //      
        //      Continue?                          Yes.  No.
        // 9. Continue with upload process
        //  9.1 Generate the new save filename {GameName} [yyyy-MM-dd hh-mm-ss-fff].ext
        //  9.2 POST the new save for the rom
        //  9.3 If not successful, throw error
        //  9.4 Update the tsync file with the same [yyyy-MM-dd hh-mm-ss-fff] as the file name for both values
        private async Task<bool> UploadSaveAsync(RomMGameInfo gameInfo, string[] files, string saveDir, CancellationToken token)
        {
            Logger.Debug($"UploadSaveAsync: {gameInfo.RomMId}");

            // get the tsync file
            var tsyncFile = files.Where(f => f.EndsWith(tsyncFileExtension)).FirstOrDefault();
            var hasTsync = tsyncFile != null;
            if (!hasTsync)
            {
                //build the tsync path to save later
                var newTsyncFileName = $"{Path.GetFileNameWithoutExtension(gameInfo.FileName)}{tsyncFileExtension}";
                tsyncFile = Path.Combine(saveDir, newTsyncFileName);
            }

            // get the remaining save files
            // TODO handle rtc files
            // just ignore for now until it's needed for something important
            var rtcFile = files.Where(f => f.EndsWith(realTimeClockFileExtension)).FirstOrDefault();
            var saveFiles = files.Except(new[] { tsyncFile, rtcFile });
            if (saveFiles.Count() <= 0) return true;

            // check single file
            if (saveFiles.Count() > 1) { 
                throw new Exception($"Multiple save files found for game: {gameInfo.FileName} rom: {gameInfo.RomMId}"); 
            }
            var saveFile = saveFiles.FirstOrDefault();

            // check file exists
            if (saveFile != null && File.Exists(saveFile))
            {
                DateTime currentLocalSaveTime = new DateTime(File.GetLastWriteTimeUtc(saveFile).Ticks / 10000 * 10000, DateTimeKind.Utc); //milisecond precission
                DateTime lastServerSaveTime = DateTime.MinValue;
                DateTime lastLocalSaveTime = DateTime.MinValue;
                int targetSaveId = 0;

                if(hasTsync)
                {
                    var lines = File.ReadAllLines(tsyncFile);

                    if (lines.Length > 0)
                    {
                        int.TryParse(lines[0], out targetSaveId);
                    }

                    if (lines.Length > 1)
                    {
                        lastServerSaveTime = ParseTsyncFormat(lines[1]);
                    }

                    if(lines.Length > 2)
                    {
                        lastLocalSaveTime = ParseTsyncFormat(lines[2]);
                    }
                }

                // does save need to be uploaded?
                Logger.Debug($"Begin sync: {gameInfo.RomMId}");
                Logger.Debug($"New Local Save Time: {currentLocalSaveTime} Last Server Time: {lastServerSaveTime} Last Local Save Time: {lastLocalSaveTime}");
                if (currentLocalSaveTime > lastLocalSaveTime)
                {
                    Logger.Debug($"File needs upload: {gameInfo.RomMId}");
                    var overwrite = false;
                    RomMSave latestSave = null;
                    if(targetSaveId > 0)
                    {
                        latestSave = GetRomMSave(targetSaveId);
                        var currentServerSaveDate = GetRomMSaveDate(latestSave);

                        // check that the server save is the same timestamp as local if we don't have a tsync file
                        if(!hasTsync && currentLocalSaveTime == currentServerSaveDate)
                        {
                            // create the new tsync and skip the upload
                            Logger.Debug("Server matches local save.");
                            WriteTsync(tsyncFile, currentLocalSaveTime, latestSave);
                            return true;
                        }

                        if (currentServerSaveDate == lastServerSaveTime) //no save update to the target save
                            overwrite = true;

                        // 7. Check if the timestamp matches the tsync
                        if(currentServerSaveDate > lastServerSaveTime)
                        {
                            // TBD Somehow show warning on game info page for user to resolve, for now log and continue
                            Logger.Warn($@"[tsync mismatch]: {gameInfo.RomMId} A new save file was created after the last sync was completed.
                                            Continuing with sync could result in lost save data.
                                                Synced Server Save:  {lastServerSaveTime.ToString(tsyncDateFormat)}
                                                New Server Save: {currentServerSaveDate.ToString(tsyncDateFormat)}
                                                New Local Save:    {currentLocalSaveTime.ToString(tsyncDateFormat)}");

                            overwrite = false;
                        }
                        // 8. Check current Date Modified UTC is > the latest server save
                        if(currentServerSaveDate > currentLocalSaveTime)
                        {
                            // TBD Somehow show warning on game info page for user to resolve, for now log and continue
                            Logger.Warn($@"[save outdated]: {gameInfo.RomMId} A more recent save file exists on the server.
                                            Continuing with sync could result in lost save data.
                                                New Server Save: {currentServerSaveDate.ToString(tsyncDateFormat)}
                                                New Local Save:    {currentLocalSaveTime.ToString(tsyncDateFormat)}");

                            overwrite = false;
                        }
                    }
                    // 9. Continue with upload process

                    //  9.1 Generate the new save filename {GameName} [yyyy-MM-dd hh-mm-ss-fff].ext
                    var gameName = Path.GetFileNameWithoutExtension(gameInfo.FileName);
                    var saveExt = Path.GetExtension(saveFile);
                    var newSaveFileName = $"{gameName} {currentLocalSaveTime.ToString(tsyncDateFormat)}{saveExt}";
                    if (overwrite && latestSave != null)
                    {
                        //use the existing filename to overwrite the save
                        newSaveFileName = latestSave?.FileName;
                    }
                    //  9.2 POST the new save for the rom

                    using (var form = new MultipartFormDataContent())
                    {
                        using (var fileStream = File.OpenRead(saveFile))
                        {
                            // Create StreamContent from the file stream
                            var streamContent = new StreamContent(fileStream);

                            form.Add(streamContent, "saveFile", newSaveFileName);

                            NameValueCollection queryParams = new NameValueCollection
                            {
                                { "rom_id", gameInfo.RomMId.ToString() },
                                { "emulator", gameInfo.Mapping.EmulatorProfile.Name.ToLower() },
                            };

                            // Send the POST request
                            string url = $"{Settings.RomMHost}/api/saves";
                            Logger.Debug($"Uploading save {newSaveFileName}");
                            HttpResponseMessage response = await RomM.PostFormData(url, form, queryParams);
                            //  9.3 If not successful, throw error
                            response.EnsureSuccessStatusCode();
                            Logger.Debug($"Uploading complete {newSaveFileName}");

                            var newSave = ParseSaveResponse(response);
                            //  9.4 Update the tsync file with the same [yyyy-MM-dd hh-mm-ss-fff] as the file name for both values
                            WriteTsync(tsyncFile, currentLocalSaveTime, newSave);
                        }
                    }
                }
                else
                {
                    Logger.Debug($"File upload skipped: {gameInfo.RomMId}");
                }
            }

            return true;
        }

        private void WriteTsync(string tsyncFile, DateTime localFileUpdateTime, RomMSave newSave)
        {
            // TODO convert this to json and class
            Logger.Debug($"Writing tsync for {newSave.FileNameNoTags}");
            var fileContents = new StringBuilder();
            fileContents.AppendLine(newSave.Id.ToString());
            fileContents.AppendLine(GetRomMSaveDate(newSave).ToString(tsyncDateFormat));
            fileContents.AppendLine(localFileUpdateTime.ToString(tsyncDateFormat));

            File.WriteAllText(tsyncFile, fileContents.ToString());
            Logger.Debug($"Finished writing tsync for {newSave.FileNameNoTags}");
        }

        // Delete
        // 1. Sync game saves
        // 2. Delete the local save files on uninstall
        public async Task<bool> SyncAndUninstallSaveAsync(Game game, CancellationToken token)
        {
            // Sync saves for game
            return await SyncSavesAsync(game, token);

            // TODO Delete local save files

        }
    }
}
