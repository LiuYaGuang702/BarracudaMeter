using System;

namespace BarracudaXControl
{
    internal sealed class MeterState
    {
        public bool ReceiverConnected;
        public bool HeadsetConnected;
        public bool BatteryAvailable;
        public int RawBatteryPercent = -1;
        public int DisplayBatteryPercent = -1;
        public ChargingStatus ChargingStatus = ChargingStatus.Unknown;
        public bool IsRefreshing;
        public int ConsecutiveFailures;
        public DateTime LastSuccessfulUpdate;

        public MeterState Clone()
        {
            return (MeterState)MemberwiseClone();
        }
    }

    internal sealed class MeterStateChangedEventArgs : EventArgs
    {
        public MeterStateChangedEventArgs(MeterState state)
        {
            State = state;
        }

        public MeterState State { get; private set; }
    }
}

