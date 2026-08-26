namespace BarracudaXControl
{
    internal enum MeterNotificationKind
    {
        None,
        LowBattery,
        ChargingStarted,
        FullBattery
    }

    internal sealed class NotificationTracker
    {
        private const int LowBatteryThreshold = 20;
        private ChargingStatus previousChargingStatus = ChargingStatus.Unknown;
        private int consecutiveLowSamples;
        private bool lowBatteryLatched;
        private bool sawCharging;
        private bool fullBatteryLatched;

        public MeterNotificationKind Evaluate(MeterState state, bool lowBatteryEnabled)
        {
            if (!state.HeadsetConnected)
            {
                ResetConnection();
                return MeterNotificationKind.None;
            }

            MeterNotificationKind result = MeterNotificationKind.None;
            if (state.ChargingStatus == ChargingStatus.Charging &&
                previousChargingStatus != ChargingStatus.Charging)
            {
                sawCharging = true;
                result = MeterNotificationKind.ChargingStarted;
            }
            previousChargingStatus = state.ChargingStatus;

            if (sawCharging && state.BatteryAvailable && state.RawBatteryPercent >= 100)
            {
                if (!fullBatteryLatched)
                {
                    fullBatteryLatched = true;
                    return MeterNotificationKind.FullBattery;
                }
            }
            else if (state.BatteryAvailable && state.RawBatteryPercent < 100)
            {
                fullBatteryLatched = false;
            }

            if (!lowBatteryEnabled || !state.BatteryAvailable)
            {
                consecutiveLowSamples = 0;
                return result;
            }

            if (state.RawBatteryPercent >= LowBatteryThreshold + 5)
            {
                lowBatteryLatched = false;
                consecutiveLowSamples = 0;
                return result;
            }

            if (state.RawBatteryPercent <= LowBatteryThreshold)
            {
                consecutiveLowSamples++;
                if (!lowBatteryLatched && consecutiveLowSamples >= 2)
                {
                    lowBatteryLatched = true;
                    return MeterNotificationKind.LowBattery;
                }
            }
            else
            {
                consecutiveLowSamples = 0;
            }
            return result;
        }

        private void ResetConnection()
        {
            previousChargingStatus = ChargingStatus.Unknown;
            consecutiveLowSamples = 0;
            lowBatteryLatched = false;
            sawCharging = false;
            fullBatteryLatched = false;
        }
    }
}
