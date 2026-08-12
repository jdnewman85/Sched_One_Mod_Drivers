using System;

namespace Drivers
{
    /// <summary>
    /// One question, answered safely: is this game instance the authority for employees
    /// and vehicles? Schedule I runs FishNet even in singleplayer (the local player hosts),
    /// so "am I the server" is true for solo play and for a multiplayer host, and false
    /// only when this player joined someone else's session.
    ///
    /// Everything the mod does - moving vans, steering employees, granting dock slots -
    /// acts on server-authoritative state, so a joining client must not do any of it:
    /// at best the server immediately overwrites the change, at worst the two fight.
    /// The host's mod drives everything; clients simply watch the synced results.
    /// </summary>
    internal static class Net
    {
        private static float _checkedAt = float.NegativeInfinity;
        private static bool _isAuthority = true;
        private static bool _reportedClient;

        /// <summary>Cached a few seconds - this is asked on the tick.</summary>
        internal static bool IsAuthority
        {
            get
            {
                float now = UnityEngine.Time.realtimeSinceStartup;
                if (now - _checkedAt > 5f)
                {
                    _checkedAt = now;
                    _isAuthority = ReadAuthority();
                }
                return _isAuthority;
            }
        }

        private static bool ReadAuthority()
        {
            try
            {
                // IsServer is false before networking starts as well as on a pure client.
                // A menu scene without networking must not read as "client" - the roster
                // logic never runs there anyway - so only an active client connection
                // with no server flips this off.
                if (Il2CppFishNet.InstanceFinder.IsServer) return true;
                if (Il2CppFishNet.InstanceFinder.IsClientOnly)
                {
                    if (!_reportedClient)
                    {
                        _reportedClient = true;
                        DriversMod.Log("Joined a multiplayer session as a client - Drivers " +
                                       "is host-side, so this instance stays idle. The " +
                                       "host's drivers still work for everyone.");
                    }
                    return false;
                }
                return true;
            }
            catch
            {
                // No FishNet to ask (or interop hiccup) - solo behaviour is the safe default.
                return true;
            }
        }

        internal static void ResetSceneState()
        {
            _checkedAt = float.NegativeInfinity;
            _isAuthority = true;
            _reportedClient = false;
        }
    }
}
