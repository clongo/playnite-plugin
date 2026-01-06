using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RomM.Models.RomM.Rom
{
    public class RomMSave
    {
        [JsonProperty("id")]
        public int Id { get; set; }

        [JsonProperty("rom_id")]
        public int RomId { get; set; }

        [JsonProperty("user_id")]
        public int UserId { get; set; }

        [JsonProperty("file_name")]
        public string FileName { get; set; }

        [JsonProperty("file_name_no_tags")]
        public string FileNameNoTags { get; set; }

        [JsonProperty("file_name_no_ext")]
        public string FileNameNoExt { get; set; }

        [JsonProperty("file_extension")]
        public string FileExtension { get; set; }

        [JsonProperty("file_path")]
        public string FilePath { get; set; }

        [JsonProperty("file_size_bytes")]
        public int FileSizeBytes { get; set; }

        [JsonProperty("full_path")]
        public string FullPath { get; set; }

        [JsonProperty("download_path")]
        public string DownloadPath { get; set; }

        [JsonProperty("missing_from_fs")]
        public bool MissingFromFs { get; set; }

        [JsonProperty("created_at")]
        public DateTime CreatedAt { get; set; }

        [JsonProperty("updated_at")]
        public DateTime UpdatedAt { get; set; }

        [JsonProperty("emulator")]
        public string Emulator { get; set; }

        [JsonProperty("screenshot")]
        public RomMScreenshot Screenshot { get; set; }
    }
}
