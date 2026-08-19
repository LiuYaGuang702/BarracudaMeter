using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace BarracudaXControl
{
    [DataContract]
    internal sealed class MeterSettings
    {
        [DataMember]
        public bool LowBatteryNotificationsEnabled = true;

        [DataMember]
        public bool UseNumberIcon = true;

        [OnDeserializing]
        private void RestoreDefaults(StreamingContext context)
        {
            // DataContractJsonSerializer 反序列化时可能不调用构造函数；
            // 缺失字段必须回到产品默认值，而不是被当成 false。
            LowBatteryNotificationsEnabled = true;
            UseNumberIcon = true;
        }

        public static string SettingsPath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "BarracudaMeter",
                    "settings.json");
            }
        }

        public static MeterSettings Load()
        {
            try
            {
                if (!File.Exists(SettingsPath))
                {
                    return new MeterSettings();
                }

                using (FileStream stream = File.OpenRead(SettingsPath))
                {
                    var serializer = new DataContractJsonSerializer(typeof(MeterSettings));
                    var loaded = serializer.ReadObject(stream) as MeterSettings;
                    return loaded ?? new MeterSettings();
                }
            }
            catch
            {
                return new MeterSettings();
            }
        }

        public void Save()
        {
            string temporaryPath = SettingsPath + ".tmp";
            try
            {
                string directory = Path.GetDirectoryName(SettingsPath);
                Directory.CreateDirectory(directory);

                using (FileStream stream = File.Create(temporaryPath))
                {
                    var serializer = new DataContractJsonSerializer(typeof(MeterSettings));
                    serializer.WriteObject(stream, this);
                }

                // 先写临时文件，再替换正式文件，避免设置写到一半断电留下损坏 JSON。
                if (File.Exists(SettingsPath))
                {
                    File.Replace(temporaryPath, SettingsPath, null);
                }
                else
                {
                    File.Move(temporaryPath, SettingsPath);
                }
            }
            catch
            {
                // 设置属于可选项，磁盘只读、杀毒软件占用或目录权限异常时，
                // 不应让托盘菜单事件导致整个应用退出。
                try
                {
                    if (File.Exists(temporaryPath))
                    {
                        File.Delete(temporaryPath);
                    }
                }
                catch
                {
                }
            }
        }
    }
}
