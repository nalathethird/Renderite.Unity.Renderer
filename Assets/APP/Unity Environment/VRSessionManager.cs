#if !UNITY_WINRT
using System;
using System.Collections;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.XR;
using Valve.VR;
using Renderite.Unity;
using Renderite.Shared;
using Debug = UnityEngine.Debug;

// full OpenVR session lifecycle manager
// this handles the entire VR Lifecycle from Desktop to VR and back.
// SteamVRDriver attaches this on init, or pre-attach for desktop-start.
public class VRSessionManager : MonoBehaviour
{
    public enum VRSessionState
    {
        Disconnected,   // no VR session, pure desktop, OpenVR shut down
        Suspended,      // headset taken off - OpenVR still alive, compositor suspended
        Connecting,     // loading XR device, waiting on SteamVR
        Connected,      // rendering to headset
        Disconnecting,  // shutting down OpenVR
    }

    private static VRSessionManager _instance;
    public static VRSessionManager Instance => _instance;

    // VRSessionManager should always exist regardless of start mode.
    // SteamVRDriver only runs Initialize when a VR HeadOutput is instantiated - we handle this internally as a Desktop and VR start.
    [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
    static void EnsurePersistentInstance()
    {
        if (_instance != null) return;
        var go = new UnityEngine.GameObject("[VRSessionManager]");
        DontDestroyOnLoad(go);
        var mgr = go.AddComponent<VRSessionManager>();
        // mark as desktop-start until SteamVRDriver tells us otherwise
        mgr.SetInitialStateDisconnected();
    }

    public VRSessionState State { get; private set; } = VRSessionState.Disconnected;
    public bool IsVRConnected => State == VRSessionState.Connected;
    public bool IsTransitioning => State == VRSessionState.Connecting || State == VRSessionState.Disconnecting;
    public bool IsSuspended => State == VRSessionState.Suspended;

    // (oldState, newState)
    // replace fade out with official Resonite assets for a more offical UX experience
    // (im thinking of slightly how default cloudhome works with the Resonite Rainbow color wash effect when you load in)
    // For now, we can use a simple black fade :>
    public event Action<VRSessionState, VRSessionState> SessionStateChanged;

    [Header("Transition Settings")]
    [Tooltip("Duration in seconds for the HMD fade-to-black when disconnecting VR.")]
    public float fadeOutDuration = 0.5f;

    [Tooltip("Duration in seconds for the HMD fade-in when connecting VR.")]
    public float fadeInDuration = 0.3f;

    [Tooltip("Seconds to wait after XR device load before checking readiness.")]
    public float xrLoadSettleTime = 0.5f;

    [Tooltip("Maximum seconds to wait for SteamVR connection before giving up.")]
    public float connectionTimeout = 10f;

    private Coroutine _activeTransition;
    private SteamVRDriver _cachedDriver;
    private bool _lastF8 = false;

    private void Awake()
    {
        if (_instance != null && _instance != this)
        {
            Debug.LogWarning("Duplicate VRSessionManager destroyed.");
            Destroy(this);
            return;
        }
        _instance = this;
        DontDestroyOnLoad(gameObject);
    }

    private void OnEnable()
    {
        SteamVR_Events.System(EVREventType.VREvent_Quit).Listen(OnSteamVRQuit);
        SteamVR_Events.System(EVREventType.VREvent_ProcessQuit).Listen(OnSteamVRQuit);
    }

    private void OnDisable()
    {
        SteamVR_Events.System(EVREventType.VREvent_Quit).Remove(OnSteamVRQuit);
        SteamVR_Events.System(EVREventType.VREvent_ProcessQuit).Remove(OnSteamVRQuit);
    }

    private void OnSteamVRQuit(VREvent_t vrEvent)
    {
        if (State == VRSessionState.Connected || State == VRSessionState.Suspended)
        {
            Debug.Log("SteamVR quit detected - switching back to desktop.");
            RequestVRDisconnect();
        }
    }

    private void OnDestroy()
    {
        if (_instance == this)
            _instance = null;
    }

    private void Update()
    {
        // Read F8 from the Renderite/FrooxEngine input pipeline (KeyboardState populated by KeyboardDriver).
        // We CANNOT rely on OnVR_ActiveChanged(true) for Screen-device starts because
        // InputInterface.Update() resets _nextVRactive=false every tick when !IsVRViewSupported().
        // So we drive the VR connect/disconnect directly from the renderer side.
        var inputState = RenderingManager.Instance?.Input?.State;
        bool f8Now = inputState?.keyboard?.heldKeys?.Contains(Renderite.Shared.Key.F8) == true;
        bool f8Pressed = f8Now && !_lastF8;
        _lastF8 = f8Now;

        if (f8Pressed)
        {
            if (State == VRSessionState.Connected || State == VRSessionState.Suspended)
            {
                Debug.Log("F8: Requesting VR Disconnect");
                RequestVRDisconnect();
            }
            else if (State == VRSessionState.Disconnected)
            {
                Debug.Log("F8: Requesting VR Connect");
                RequestVRConnect();
            }
        }
    }

    public void RequestVRConnect()
    {
        if (State == VRSessionState.Connected || State == VRSessionState.Connecting)
            return;

        if (_activeTransition != null)
            StopCoroutine(_activeTransition);

        _activeTransition = StartCoroutine(ConnectVRSession());
    }

    // full OpenVR shutdown - use this for explicit desktop mode switches
    public void RequestVRDisconnect()
    {
        if (State == VRSessionState.Disconnected || State == VRSessionState.Disconnecting)
            return;

        if (_activeTransition != null)
            StopCoroutine(_activeTransition);

        _activeTransition = StartCoroutine(DisconnectVRSession());
    }

    // headset removed but still connected - keeps OpenVR alive
    public void RequestVRSuspend()
    {
        if (State != VRSessionState.Connected)
            return;

        if (_activeTransition != null)
            StopCoroutine(_activeTransition);

        _activeTransition = StartCoroutine(SuspendVRSession());
    }

    // headset put back on after a proximity-based suspend
    public void RequestVRResume()
    {
        if (State != VRSessionState.Suspended)
            return;

        if (_activeTransition != null)
            StopCoroutine(_activeTransition);

        _activeTransition = StartCoroutine(ResumeVRSession());
    }

    public void SetInitialStateConnected()
    {
        Debug.Log("Initial state: Connected (VR mode).");
        SetState(VRSessionState.Connected);
    }

    public void SetInitialStateDisconnected()
    {
        Debug.Log("Initial state: Disconnected (Desktop mode).");
        SetState(VRSessionState.Disconnected);
    }

    #region Disconnect Flow (VR to Desktop)

    // headset removed but still plugged in - suspend compositor only, keep OpenVR alive
    private IEnumerator SuspendVRSession()
    {
        Debug.Log("Suspending VR session");
        SetState(VRSessionState.Disconnecting);

        CVRCompositor compositor = null;
        try { compositor = OpenVR.Compositor; } catch { }

        compositor?.FadeToColor(fadeOutDuration, 0f, 0f, 0f, 1f, false);
        if (compositor != null)
            yield return new WaitForSeconds(fadeOutDuration + 0.1f);

        compositor?.SuspendRendering(true);

        var driver = FindSteamVRDriver();
        driver?.SuspendSession();

        Debug.Log("VR suspended - waiting for headset return");
        SetState(VRSessionState.Suspended);
        _activeTransition = null;
    }

    // headset put back on - OpenVR was never torn down, just unsuspend and fade in
    private IEnumerator ResumeVRSession()
    {
        Debug.Log("Resuming VR");
        SetState(VRSessionState.Connecting);

        var driver = FindSteamVRDriver();
        driver?.ResumeSession();

        CVRCompositor compositor = null;
        try { compositor = OpenVR.Compositor; } catch { }

        if (compositor != null)
        {
            compositor.SuspendRendering(false);
            compositor.FadeToColor(0f, 0f, 0f, 0f, 1f, false);
            compositor.FadeToColor(fadeInDuration, 0f, 0f, 0f, 0f, false);
            yield return new WaitForSeconds(fadeInDuration);
        }

        Debug.Log("VR Resumed");
        SetState(VRSessionState.Connected);
        _activeTransition = null;
    }

    private IEnumerator DisconnectVRSession()
    {
        Debug.Log("Beginning VR Disconnect");
        SetState(VRSessionState.Disconnecting);

        CVRCompositor compositor = null;
        try { compositor = OpenVR.Compositor; } catch { }

        if (compositor != null)
        {
            Debug.Log("Fading headset to black...");
            compositor.FadeToColor(fadeOutDuration, 0f, 0f, 0f, 1f, false);
            yield return new WaitForSeconds(fadeOutDuration + 0.1f); // small extra buffer so fade completes
        }

        compositor?.SuspendRendering(true);

        var driver = FindSteamVRDriver();
        if (driver != null)
        {
            driver.SuspendSession();
        }

        XRSettings.enabled = false;
        yield return null;

        XRSettings.LoadDeviceByName("none");
        yield return null;

        // full shutdown of VR pipe, not just SuspendRendering (bad froox!) - make Desktop GENUINELY desktop again here
        // the reason behind this, is a genuine 
        SteamVR.SafeDispose();
        OpenVR.Shutdown();

        Debug.Log("VR Disconnect Complete");
        SetState(VRSessionState.Disconnected);
        _activeTransition = null;
    }

    #endregion

    #region Connect Flow (Desktop to VR)

    private IEnumerator ConnectVRSession()
    {
        Debug.Log("Beginning VR Connect");
        SetState(VRSessionState.Connecting);

        // prefer openvr if SteamVR is already running, otherwise try Oculus runtime first
        var loadOrder = IsSteamVRProcessRunning()
            ? new[] { "openvr", "none" }
            : new[] { "oculus", "openvr", "none" };

        XRSettings.LoadDeviceByName(loadOrder);
        yield return null;

        XRSettings.enabled = true;
        yield return new WaitForSeconds(xrLoadSettleTime);

        // XR load is async gime it a min.
        if (!XRDevice.isPresent)
        {
            Debug.LogWarning($"XR device not present. Loaded: '{XRSettings.loadedDeviceName}'. Retrying...");
            yield return new WaitForSeconds(1.0f);

            if (!XRDevice.isPresent)
            {
                Debug.LogError("XR device still not present. Aborting VR connect.");
                XRSettings.enabled = false;
                XRSettings.LoadDeviceByName("none");
                yield return null;
                SetState(VRSessionState.Disconnected);
                _activeTransition = null;
                yield break;
            }
        }

        var vrDevice = DetectLoadedVRDevice();
        Debug.Log($"XR device loaded: '{XRSettings.loadedDeviceName}' -> {vrDevice}");

        // if we started in desktop mode, _vrOutput was never created - do that here
        yield return EnsureVRHeadOutput(vrDevice);

        var driver = FindSteamVRDriver();
        if (driver != null && driver.IsSessionSuspended)
        {
            driver.ResumeSession();
        }
        else
        {
            // Covers: first-time desktop-start (driver just created by EnsureVRHeadOutput)
            // and already-active driver that needs a fresh init after a disconnect cycle.
            // ResumeSession also calls SteamVR.Initialize(true) internally.
            driver = FindSteamVRDriver(); // re-find: EnsureVRHeadOutput may have just created it
            if (driver != null)
                driver.ResumeSession();
            else
                SteamVR.Initialize(true); // no driver component at all, init directly
        }

        // wait for SteamVR to finish init
        float elapsed = 0f;
        while (SteamVR.initializedState == SteamVR.InitializedStates.Initializing && elapsed < connectionTimeout)
        {
            elapsed += Time.deltaTime;
            yield return null;
        }

        if (SteamVR.initializedState != SteamVR.InitializedStates.InitializeSuccess)
        {
            Debug.LogError($"SteamVR init failed: {SteamVR.initializedState}. Aborting.");
            XRSettings.enabled = false;
            XRSettings.LoadDeviceByName("none");
            yield return null;
            SetState(VRSessionState.Disconnected);
            _activeTransition = null;
            yield break;
        }

        CVRCompositor compositor = null;
        try { compositor = OpenVR.Compositor; } catch { }

        if (compositor != null)
        {
            compositor.SuspendRendering(false);
            // snap to black first so the fade-in doesn't flash whatever was last in the buffer
            compositor.FadeToColor(0f, 0f, 0f, 0f, 1f, false);
            compositor.FadeToColor(fadeInDuration, 0f, 0f, 0f, 0f, false);
            yield return new WaitForSeconds(fadeInDuration);
        }
        
        if (compositor != null && !compositor.CanRenderScene())
        {
            var otherPid = OpenVR.Applications?.GetCurrentSceneProcessId() ?? 0;
            Debug.LogWarning($"Connected but another process ({otherPid}) owns the VR scene. Resonite will appear in the headset once that app closes.");
        }

        Debug.Log("VR Connect Complete");
        SetState(VRSessionState.Connected);
        _activeTransition = null;
    }

    // _vrOutput is null when the app started in desktop mode (InitializeHeadOutputs skips it).
    // create correct prefab and assign it via VROutput setter.
    private IEnumerator EnsureVRHeadOutput(HeadOutputDevice device)
    {
        var rm = RenderingManager.Instance;
        if (rm == null)
        {
            Debug.LogError("RenderingManager.Instance is null!");
            yield break;
        }

        if (rm.VROutput != null)
        {
            Debug.Log("VR HeadOutput already exists.");
            yield break;
        }

        // on a VR->Desktop->VR cycle, OutputDevice is already set to the right VR device
        var targetDevice = rm.OutputDevice.IsVR() ? rm.OutputDevice : device;
        Debug.Log($"Creating VR HeadOutput for {targetDevice}...");

        HeadOutput vrOutput = HeadOutput.GetHeadObject(targetDevice);

        if (vrOutput == null)
        {
            Debug.LogError($"Failed to instantiate HeadOutput prefab for {targetDevice}!");
            yield break;
        }

        // start disabled - UpdateVR_Active will enable it
        vrOutput.gameObject.SetActive(false);

        rm.VROutput = vrOutput;
        rm.OutputDevice = targetDevice;
        Debug.Log($"Assigned VR HeadOutput ({targetDevice}) to RenderingManager");

        var drivers = vrOutput.GetComponentsInChildren<InputDriver>(true);
        foreach (var driver in drivers)
        {
            rm.Input.RegisterDriver(driver);
            Debug.Log($"Registered input driver: {driver.GetType().Name}");
        }

        yield return null; // let prefab components init
    }

    // map Unity XR device name to HeadOutputDevice enum
    private HeadOutputDevice DetectLoadedVRDevice()
    {
        var name = XRSettings.loadedDeviceName.ToLower();
        if (name.Contains("oculus"))
            return Application.platform == RuntimePlatform.Android
                ? HeadOutputDevice.OculusQuest
                : HeadOutputDevice.Oculus;
        // openvr covers SteamVR and WindowsMR - reuse rm.OutputDevice if it was WindowsMR
        var rm = RenderingManager.Instance;
        if (rm?.OutputDevice == HeadOutputDevice.WindowsMR)
            return HeadOutputDevice.WindowsMR;
        return HeadOutputDevice.SteamVR;
    }

    #endregion

    #region Helpers

    private void SetState(VRSessionState newState)
    {
        var oldState = State;
        if (oldState == newState)
            return;

        State = newState;

        // Push renderer VR output intent. Only settled states write the override;
        // Connecting/Disconnecting leave the current value so the output doesn't flicker mid-transition.
        var rm = RenderingManager.Instance;
        if (rm != null)
        {
            switch (newState)
            {
                case VRSessionState.Connected:
                    rm.VRRenderingActive = true;
                    break;
                case VRSessionState.Disconnected:
                case VRSessionState.Suspended:
                    rm.VRRenderingActive = false;
                    break;
                // Connecting / Disconnecting: intentionally no change
            }
        }

        Debug.Log($"VRSessionManager state: {oldState} -> {newState}");

        try
        {
            SessionStateChanged?.Invoke(oldState, newState);
        }
        catch (Exception ex)
        {
            Debug.LogError($"Exception in SessionStateChanged handler: {ex}");
        }
    }

    private SteamVRDriver FindSteamVRDriver()
    {
        if (_cachedDriver != null)
            return _cachedDriver;

        var rm = RenderingManager.Instance;
        if (rm?.VROutput != null)
        {
            _cachedDriver = rm.VROutput.GetComponentInChildren<SteamVRDriver>(true);
            if (_cachedDriver != null)
                return _cachedDriver;
        }

        // fall back to scene search if VROutput if dead connection
        _cachedDriver = FindObjectOfType<SteamVRDriver>();
        return _cachedDriver;
    }

    // is the HMD physically plugged in? true even when no one is wearing it.
    // used to distinguish headset removal (proximity sensor) from a genuine disconnect.
    private static bool IsHMDStillConnected()
    {
        try
        {
            return OpenVR.System?.IsTrackedDeviceConnected(OpenVR.k_unTrackedDeviceIndex_Hmd) == true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsSteamVRProcessRunning()
    {
        try
        {
            return Process.GetProcessesByName("vrcompositor").Length > 0
                && Process.GetProcessesByName("vrmonitor").Length > 0;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"Error checking SteamVR processes: {ex.Message}");
            return false;
        }
    }

    #endregion
}
#endif
