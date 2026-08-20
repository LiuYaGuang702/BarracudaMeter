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

        // 自动切换默认开启。后面的端点 ID 只保存一次连接会话的恢复现场，
        // 不直接展示给用户，也不包含音频内容或任何设备隐私数据。
        [DataMember]
        public bool AutoSwitchAudioDevice = true;

        [DataMember]
        public bool AudioSwitchSessionActive;

        [DataMember]
        public string AudioSwitchTargetEndpointId = string.Empty;

        [DataMember]
        public string PreviousAudioConsoleEndpointId = string.Empty;

        [DataMember]
        public string PreviousAudioMultimediaEndpointId = string.Empty;

        [DataMember]
        public string PreviousAudioCommunicationsEndpointId = string.Empty;

        // 用户连接耳机后主动选择扬声器时，本次连接内不再抢回耳机。
        // 耳机断开或用户关闭功能后清除，下次连接才恢复自动接管。
        [DataMember]
        public bool AudioSwitchManualOverrideActive;

        [OnDeserializing]
        private void RestoreDefaults(StreamingContext context)
        {
            // DataContractJsonSerializer 反序列化时可能不调用构造函数；
            // 缺失字段必须回到产品默认值，而不是被当成 false。
            LowBatteryNotificationsEnabled = true;
            UseNumberIcon = true;
            AutoSwitchAudioDevice = true;
            AudioSwitchTargetEndpointId = string.Empty;
            PreviousAudioConsoleEndpointId = string.Empty;
            PreviousAudioMultimediaEndpointId = string.Empty;
            PreviousAudioCommunicationsEndpointId = string.Empty;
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
                    if (loaded == null)
                    {
                        return new MeterSettings();
                    }

                    // 设置文件允许跨版本沿用。旧版本没有音频字段，损坏或缺失的
                    // 端点 ID 必须在进入状态机前归一化，避免恢复到空设备。
                    loaded.NormalizeAudioSwitchState();
                    return loaded;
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

        /// <summary>
        /// 修正从旧版或手工编辑 JSON 中读到的无效音频会话状态。
        /// </summary>
        private void NormalizeAudioSwitchState()
        {
            AudioSwitchTargetEndpointId = AudioSwitchTargetEndpointId ?? string.Empty;
            PreviousAudioConsoleEndpointId = PreviousAudioConsoleEndpointId ?? string.Empty;
            PreviousAudioMultimediaEndpointId = PreviousAudioMultimediaEndpointId ?? string.Empty;
            PreviousAudioCommunicationsEndpointId = PreviousAudioCommunicationsEndpointId ?? string.Empty;

            // 没有目标端点就不可能存在有效恢复会话，直接清空残留现场。
            if (AudioSwitchSessionActive &&
                string.IsNullOrWhiteSpace(AudioSwitchTargetEndpointId))
            {
                AudioSwitchSessionActive = false;
                PreviousAudioConsoleEndpointId = string.Empty;
                PreviousAudioMultimediaEndpointId = string.Empty;
                PreviousAudioCommunicationsEndpointId = string.Empty;
            }

            // 功能关闭时不保留手动覆盖锁，否则重新开启后会一直不接管。
            if (!AutoSwitchAudioDevice)
            {
                AudioSwitchManualOverrideActive = false;
            }
        }
    }
}
