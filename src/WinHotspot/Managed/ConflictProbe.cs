using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace WinHotspot;

// Windows gives tethering priority over a Wi-Fi Direct publisher. Inspect only the
// operational state. Restricted profiles must not prevent offline publishing.
internal static class ConflictProbe
{
    internal static bool? TetheringActive()
    {
        bool observed = false, incomplete = false;
        bool Active(ConnectionProfile profile)
        {
            try
            {
                var state = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile)
                    .TetheringOperationalState;
                observed = true;
                if (state == TetheringOperationalState.Unknown) incomplete = true;
                return state is TetheringOperationalState.On or TetheringOperationalState.InTransition;
            }
            catch { incomplete = true; return false; }
        }

        try
        {
            if (NetworkInformation.GetInternetConnectionProfile() is { } current && Active(current)) return true;
        }
        catch { incomplete = true; }
        try
        {
            if (NetworkInformation.GetConnectionProfiles().Any(Active)) return true;
        }
        catch { incomplete = true; }
        return observed && !incomplete ? false : null;
    }
}
