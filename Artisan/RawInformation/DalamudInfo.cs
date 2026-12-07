using ECommons;
using ECommons.DalamudServices;
using System;

namespace Artisan.RawInformation
{
    internal static class DalamudInfo
    {
        public static bool StagingChecked = false;
        public static bool IsStaging = false;
        public static bool IsOnStaging()
        {
            if (StagingChecked)
            {
                return IsStaging;
            }

            try
            {
                var v = Svc.PluginInterface.GetDalamudVersion();
                // BetaTrack may be null on client distributions that do not expose a staging track.
                if (string.Equals(v.BetaTrack, "release", StringComparison.CurrentCultureIgnoreCase))
                {
                    StagingChecked = true;
                    IsStaging = false;
                    return false;
                }
                else
                {
                    StagingChecked = false;
                    IsStaging = true;
                    return true;
                }
            }
            catch (Exception ex)
            {
                ex.Log("Unable to determine Dalamud staging track");
                StagingChecked = true;
                IsStaging = false;
                return false;
            }
        }
    }
}