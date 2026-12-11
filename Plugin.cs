using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;

namespace EntropyDevTools
{
    [BepInPlugin("local.entropy.devtools", "Entropy DevTools", "1.2.0")]
    public class Plugin : BaseUnityPlugin
    {
        // Plain C# object: keeps working even if this plugin's GameObject gets destroyed by the game.
        internal static DevTools Core;

        private void Awake()
        {
            Core = new DevTools(Config, Logger);

            try
            {
                Harmony harmony = new Harmony("local.entropy.devtools");
                harmony.PatchAll(typeof(GameManagerUpdatePatch));
                Logger.LogInfo("Harmony patch on GameManager.Update applied");
            }
            catch (Exception e)
            {
                Logger.LogError("Harmony patch failed, falling back to overlay object only: " + e);
            }

            Core.EnsureOverlay();
        }
    }

    [HarmonyPatch(typeof(GameManager), "Update")]
    internal static class GameManagerUpdatePatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            if (Plugin.Core != null)
            {
                Plugin.Core.Drive("harmony");
            }
        }
    }

    // Hidden helper object that carries OnGUI (and a fallback Update). Re-created if the game destroys it.
    internal class OverlayBehaviour : MonoBehaviour
    {
        private void Update()
        {
            if (Plugin.Core != null)
            {
                Plugin.Core.Drive("overlay");
            }
        }

        public void OnGUI()
        {
            if (Plugin.Core != null)
            {
                Plugin.Core.OnGUI();
            }
        }
    }

    internal class DevTools
    {
        private readonly ConfigFile cfg;
        private readonly ManualLogSource log;

        // ---------------------------------------------------------------- config
        private ConfigEntry<bool> cForceDebug;
        private ConfigEntry<bool> cAutoCheats;

        private ConfigEntry<bool> cFreeCamKeys;
        private ConfigEntry<bool> cFreezeWorld;
        private ConfigEntry<bool> cLockRotSpeed;
        private ConfigEntry<bool> cMouseLook;
        private ConfigEntry<float> cMouseSens;
        private ConfigEntry<float> cBaseExp;
        private ConfigEntry<float> cMaxExp;
        private ConfigEntry<float> cBoostExp;

        private ConfigEntry<Key> cColKey;
        private ConfigEntry<float> cColRadius;
        private ConfigEntry<bool> cColTriggers;
        private ConfigEntry<bool> cMeshEdges;
        private ConfigEntry<int> cMeshMaxTris;
        private ConfigEntry<Key> cRadiusUpKey;
        private ConfigEntry<Key> cRadiusDownKey;
        private ConfigEntry<float> cRadiusStep;

        private ConfigEntry<Key> cProbeKey;
        private ConfigEntry<float> cProbeRange;
        private ConfigEntry<float> cProbeSpacing;

        // ---------------------------------------------------------------- reflection (private members of the game)
        private const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo SoftPausingField = typeof(FreeCameraController).GetField("softPausing", BF);
        private static readonly MethodInfo ToggleSoftPauseMethod = typeof(FreeCameraController).GetMethod("ToggleSoftPause", BF);

        // ---------------------------------------------------------------- state
        private bool errorLogged;
        private bool autoCheatsDone;
        private bool bindingsAdded;
        private bool wasActive;
        private bool boosting;
        private float savedExp;

        private bool showColliders;
        private bool showProbes;
        private float nextScan;
        private float slopeLimit = 45f;

        private struct Probe
        {
            public Vector3 point;
            public Vector3 normal;
            public bool steep;
        }
        private readonly List<Probe> probes = new List<Probe>();
        private readonly RaycastHit[] rayHits = new RaycastHit[16];
        private Camera viewCam;
        private readonly Collider[] buffer = new Collider[4096];
        private readonly List<Collider> cols = new List<Collider>();
        private Texture2D whiteTex;
        private int lineBudget;

        private class MeshData
        {
            public Vector3[] verts;
            public int[] tris;
        }
        private readonly Dictionary<Mesh, MeshData> meshCache = new Dictionary<Mesh, MeshData>();

        private static readonly Color SolidColor = new Color(0.2f, 1f, 0.3f, 0.9f);
        private static readonly Color TriggerColor = new Color(1f, 0.7f, 0.1f, 0.9f);
        private static readonly Color MeshColor = new Color(0.3f, 0.9f, 1f, 0.75f);
        private static readonly Color CharColor = new Color(1f, 0.3f, 0.9f, 0.9f);

        // ---------------------------------------------------------------- setup
        public DevTools(ConfigFile cfgFile, ManualLogSource logSource)
        {
            cfg = cfgFile;
            log = logSource;

            cForceDebug = cfg.Bind("General", "ForceDebugBuild", true,
                "Set GameManager.debugBuild = true so the built-in cheats (backquote menu, LHP42, hotkeys) work.");
            cAutoCheats = cfg.Bind("General", "AutoEnableCheats", true,
                "Turn Cheats.cheatsOn on once at startup (same as typing LHP42). You can still toggle it off in game.");

            cFreeCamKeys = cfg.Bind("FreeCam", "AddKeyboardBindings", true,
                "WASD move, Q/E down/up, arrows rotate, Z/C roll, [ ] speed, F snap to main camera (hold), R reset rotation.");
            cFreezeWorld = cfg.Bind("FreeCam", "SoftPauseWhileActive", true,
                "Soft-pause the game while free camera is on so the player does not walk around with your WASD.");
            cLockRotSpeed = cfg.Bind("FreeCam", "LockRotationSpeed", true,
                "Keep rotation speed constant instead of scaling it with movement speed.");
            cMouseLook = cfg.Bind("FreeCam", "MouseLookWithRightButton", true,
                "Hold the right mouse button and move the mouse to look around.");
            cMouseSens = cfg.Bind("FreeCam", "MouseSensitivity", 0.12f, "Degrees per pixel.");
            cBaseExp = cfg.Bind("FreeCam", "BaseSpeedExp", 1.0f,
                "Starting speed as a power of 10. 0 = 1 unit/s, 1 = 10 units/s, 2 = 100 units/s.");
            cMaxExp = cfg.Bind("FreeCam", "MaxSpeedExp", 3.0f,
                "Highest speed power. The game's default is 2.");
            cBoostExp = cfg.Bind("FreeCam", "ShiftBoostExp", 1.0f,
                "Holding Shift adds this to the speed power (1 = 10x faster).");

            cColKey = cfg.Bind("Colliders", "ToggleKey", Key.F9, "Key that toggles the collider overlay.");
            cColRadius = cfg.Bind("Colliders", "Radius", 25f, "Only colliders within this distance of the camera are drawn.");
            cColTriggers = cfg.Bind("Colliders", "IncludeTriggers", true, "Also draw trigger colliders (orange).");
            cMeshEdges = cfg.Bind("Colliders", "DrawMeshEdges", true,
                "Draw wireframe of small readable mesh colliders. Others fall back to their bounding box.");
            cMeshMaxTris = cfg.Bind("Colliders", "MeshMaxTriangles", 200,
                "Mesh colliders with more triangles than this are drawn as a bounding box.");

            cRadiusUpKey = cfg.Bind("Colliders", "RadiusUpKey", Key.PageUp, "Increase the collider radius while playing.");
            cRadiusDownKey = cfg.Bind("Colliders", "RadiusDownKey", Key.PageDown, "Decrease the collider radius while playing.");
            cRadiusStep = cfg.Bind("Colliders", "RadiusStep", 5f, "How much one key press changes the radius.");

            cProbeKey = cfg.Bind("Probes", "ToggleKey", Key.F10,
                "Toggle surface probes around the player (red = steeper than the player's slope limit, i.e. blocks walking).");
            cProbeRange = cfg.Bind("Probes", "Range", 6f, "Half-size of the probe grid around the player, in units.");
            cProbeSpacing = cfg.Bind("Probes", "Spacing", 0.5f, "Distance between probe points.");

            log.LogInfo("Entropy DevTools loaded. Collider overlay key: " + cColKey.Value);
        }

        private int lastFrame = -1;
        private bool driverLogged;
        private GameObject overlayGo;

        public void EnsureOverlay()
        {
            if (overlayGo != null)
            {
                return;
            }
            overlayGo = new GameObject("EntropyDevToolsOverlay");
            overlayGo.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(overlayGo);
            overlayGo.AddComponent<OverlayBehaviour>();
            log.LogInfo("Overlay object created");
        }

        // Called from two places (Harmony postfix and the overlay object); only the first call per frame does work.
        public void Drive(string source)
        {
            int frame = Time.frameCount;
            if (frame == lastFrame)
            {
                return;
            }
            lastFrame = frame;

            if (!driverLogged)
            {
                driverLogged = true;
                log.LogInfo("Driver running via: " + source);
            }

            try
            {
                EnsureOverlay();
                Tick();
            }
            catch (Exception e)
            {
                if (!errorLogged)
                {
                    errorLogged = true;
                    log.LogError(e);
                }
            }
        }

        private void Tick()
        {
            GameManager gm = SingleInstance<GameManager>.Instance;
            if (gm != null)
            {
                if (cForceDebug.Value && !gm.debugBuild)
                {
                    gm.debugBuild = true;
                    log.LogInfo("debugBuild enabled");
                }
                if (cAutoCheats.Value && !autoCheatsDone && gm.debugBuild)
                {
                    Cheats.cheatsOn = true;
                    autoCheatsDone = true;
                    log.LogInfo("cheatsOn enabled");
                }
            }

            Keyboard kb = Keyboard.current;
            Camera freeCamCamera = FreeCamTick(kb);

            if (kb != null && kb[cColKey.Value].wasPressedThisFrame)
            {
                showColliders = !showColliders;
                Notify(showColliders ? "Collider overlay ON" : "Collider overlay OFF");
            }

            if (kb != null)
            {
                if (kb[cRadiusUpKey.Value].wasPressedThisFrame)
                {
                    ChangeRadius(cRadiusStep.Value);
                }
                else if (kb[cRadiusDownKey.Value].wasPressedThisFrame)
                {
                    ChangeRadius(-cRadiusStep.Value);
                }

                if (kb[cProbeKey.Value].wasPressedThisFrame)
                {
                    showProbes = !showProbes;
                    Notify(showProbes ? "Surface probes ON" : "Surface probes OFF");
                }
            }

            viewCam = freeCamCamera != null ? freeCamCamera : Camera.main;
            if ((showColliders || showProbes) && viewCam != null && Time.unscaledTime >= nextScan)
            {
                nextScan = Time.unscaledTime + 0.25f;
                if (showColliders)
                {
                    ScanColliders(viewCam.transform.position);
                }
                if (showProbes)
                {
                    ScanProbes();
                }
            }
        }

        private void ChangeRadius(float delta)
        {
            cColRadius.Value = Mathf.Clamp(cColRadius.Value + delta, 2f, 300f);
            nextScan = 0f; // rescan right away
            Notify("Collider radius: " + cColRadius.Value.ToString("0"));
        }

        private void Notify(string msg)
        {
            try
            {
                Notifications n = SingleInstance<Notifications>.Instance;
                if (n != null)
                {
                    n.NotifyPopup(null, msg, 2f);
                }
            }
            catch (Exception)
            {
            }
        }

        // ---------------------------------------------------------------- free camera
        // Returns the free camera's Camera component while it is active, otherwise null.
        private Camera FreeCamTick(Keyboard kb)
        {
            FreeCameraController fcc = SingleInstance<FreeCameraController>.Instance;
            if (fcc == null)
            {
                return null;
            }

            if (cFreeCamKeys.Value && !bindingsAdded)
            {
                AddBindings(fcc);
            }

            Behaviour camBehaviour = fcc.cam;
            bool active = camBehaviour != null && camBehaviour.isActiveAndEnabled;

            if (active && !wasActive)
            {
                OnFreeCamStart(fcc);
            }
            else if (!active && wasActive)
            {
                boosting = false;
            }
            wasActive = active;

            if (!active)
            {
                return null;
            }

            // Shift = temporary speed boost
            bool shift = kb != null && (kb.leftShiftKey.isPressed || kb.rightShiftKey.isPressed);
            if (shift && !boosting)
            {
                savedExp = fcc.speedExp;
                fcc.speedExp = Mathf.Min(savedExp + cBoostExp.Value, fcc.maxSpeedExp);
                boosting = true;
            }
            else if (!shift && boosting)
            {
                fcc.speedExp = savedExp;
                boosting = false;
            }

            // Right mouse button = mouse look
            Mouse mouse = Mouse.current;
            if (cMouseLook.Value && mouse != null && mouse.rightButton.isPressed)
            {
                Vector2 d = mouse.delta.ReadValue();
                float s = cMouseSens.Value;
                Transform t = camBehaviour.transform;
                t.rotation = Quaternion.Euler(0f, d.x * s, 0f) * t.rotation;
                t.rotation = t.rotation * Quaternion.Euler(-d.y * s, 0f, 0f);
            }

            Camera cam = camBehaviour as Camera;
            if (cam == null)
            {
                cam = camBehaviour.GetComponent<Camera>();
            }
            return cam;
        }

        private void OnFreeCamStart(FreeCameraController fcc)
        {
            boosting = false;
            fcc.maxSpeedExp = cMaxExp.Value;
            fcc.speedExp = Mathf.Clamp(cBaseExp.Value, fcc.minSpeedExp, fcc.maxSpeedExp);
            if (cLockRotSpeed.Value)
            {
                fcc.angularSpeedScaling = 0f;
            }

            if (cFreezeWorld.Value && SoftPausingField != null && ToggleSoftPauseMethod != null)
            {
                bool paused = (bool)SoftPausingField.GetValue(fcc);
                if (!paused)
                {
                    // The game's own ToggleFreeCamera will undo this when the camera is switched off.
                    ToggleSoftPauseMethod.Invoke(fcc, null);
                }
            }
        }

        // Bindings can only be added while the action map is disabled, i.e. while free camera is off.
        private void AddBindings(FreeCameraController fcc)
        {
            InputActionAsset asset = fcc.freeCamActions;
            if (asset == null || asset.enabled)
            {
                return;
            }
            bindingsAdded = true;

            try
            {
                InputAction moveXZ = asset.FindAction("FreeCam/MoveXZ");
                if (moveXZ != null)
                {
                    moveXZ.AddCompositeBinding("2DVector")
                        .With("Up", "<Keyboard>/w")
                        .With("Down", "<Keyboard>/s")
                        .With("Left", "<Keyboard>/a")
                        .With("Right", "<Keyboard>/d");
                }

                InputAction moveY = asset.FindAction("FreeCam/MoveY");
                if (moveY != null)
                {
                    moveY.AddCompositeBinding("1DAxis")
                        .With("Negative", "<Keyboard>/q")
                        .With("Positive", "<Keyboard>/e");
                }

                InputAction rotXY = asset.FindAction("FreeCam/RotXY");
                if (rotXY != null)
                {
                    rotXY.AddCompositeBinding("2DVector")
                        .With("Up", "<Keyboard>/upArrow")
                        .With("Down", "<Keyboard>/downArrow")
                        .With("Left", "<Keyboard>/leftArrow")
                        .With("Right", "<Keyboard>/rightArrow");
                }

                InputAction rotZ = asset.FindAction("FreeCam/RotZ");
                if (rotZ != null)
                {
                    rotZ.AddCompositeBinding("1DAxis")
                        .With("Negative", "<Keyboard>/z")
                        .With("Positive", "<Keyboard>/c");
                }

                InputAction speed = asset.FindAction("FreeCam/ChangeSpeed");
                if (speed != null)
                {
                    speed.AddCompositeBinding("1DAxis")
                        .With("Negative", "<Keyboard>/leftBracket")
                        .With("Positive", "<Keyboard>/rightBracket");
                }

                InputAction snap = asset.FindAction("FreeCam/Snap");
                if (snap != null)
                {
                    snap.AddBinding("<Keyboard>/f");
                }

                InputAction reset = asset.FindAction("FreeCam/Reset");
                if (reset != null)
                {
                    reset.AddBinding("<Keyboard>/r");
                }

                log.LogInfo("FreeCam keyboard bindings added");
            }
            catch (Exception e)
            {
                log.LogError("Failed to add FreeCam bindings: " + e);
            }
        }

        // ---------------------------------------------------------------- collider overlay
        private void ScanColliders(Vector3 center)
        {
            cols.Clear();
            QueryTriggerInteraction q = cColTriggers.Value ? QueryTriggerInteraction.Collide : QueryTriggerInteraction.Ignore;
            int n = Physics.OverlapSphereNonAlloc(center, cColRadius.Value, buffer, ~0, q);
            for (int i = 0; i < n; i++)
            {
                if (buffer[i] != null)
                {
                    cols.Add(buffer[i]);
                }
            }

            // Nearest first, so the line budget is spent on what is close to you.
            cols.Sort((a, b) => (a.bounds.center - center).sqrMagnitude.CompareTo((b.bounds.center - center).sqrMagnitude));
        }

        // Closest hit that is not the player's own CharacterController.
        private bool CastFirst(Vector3 origin, Vector3 dir, float dist, out RaycastHit best)
        {
            best = default(RaycastHit);
            int n = Physics.RaycastNonAlloc(origin, dir, rayHits, dist, ~0, QueryTriggerInteraction.Ignore);
            float bestDist = float.MaxValue;
            bool found = false;
            for (int i = 0; i < n; i++)
            {
                if (rayHits[i].collider is CharacterController)
                {
                    continue;
                }
                if (rayHits[i].distance < bestDist)
                {
                    bestDist = rayHits[i].distance;
                    best = rayHits[i];
                    found = true;
                }
            }
            return found;
        }

        // Samples the surfaces around the player. This shows what actually blocks walking, including
        // steep slopes that have no collider of their own (the game also reverts "illegal climbs").
        private void ScanProbes()
        {
            probes.Clear();

            PlayerMovement pm = PlayerMovement.Get();
            if (pm == null)
            {
                return;
            }
            CharacterController cc = pm.GetComponent<CharacterController>();
            if (cc != null)
            {
                slopeLimit = cc.slopeLimit;
            }

            Vector3 pos = pm.transform.position;
            float range = Mathf.Max(1f, cProbeRange.Value);
            float step = Mathf.Max(0.2f, cProbeSpacing.Value);
            RaycastHit hit;

            // 1) vertical grid: finds the ground and its steepness
            for (float x = -range; x <= range; x += step)
            {
                for (float z = -range; z <= range; z += step)
                {
                    Vector3 o = new Vector3(pos.x + x, pos.y + 3f, pos.z + z);
                    if (CastFirst(o, Vector3.down, 8f, out hit))
                    {
                        AddProbe(hit);
                    }
                }
            }

            // 2) horizontal ring at waist height: finds walls
            float h = cc != null ? cc.height * 0.5f : 0.9f;
            Vector3 mid = pos + Vector3.up * h;
            for (int a = 0; a < 360; a += 10)
            {
                Vector3 dir = Quaternion.Euler(0f, a, 0f) * Vector3.forward;
                if (CastFirst(mid, dir, range, out hit))
                {
                    AddProbe(hit);
                }
            }
        }

        private void AddProbe(RaycastHit hit)
        {
            Probe p = new Probe();
            p.point = hit.point;
            p.normal = hit.normal;
            p.steep = Vector3.Angle(hit.normal, Vector3.up) > slopeLimit;
            probes.Add(p);
        }

        public void OnGUI()
        {
            if ((!showColliders && !showProbes) || viewCam == null || Event.current.type != EventType.Repaint)
            {
                return;
            }

            if (whiteTex == null)
            {
                whiteTex = new Texture2D(1, 1);
                whiteTex.SetPixel(0, 0, Color.white);
                whiteTex.Apply();
            }

            Color savedColor = GUI.color;
            Matrix4x4 savedMatrix = GUI.matrix;
            lineBudget = 12000;

            if (showProbes)
            {
                Color walk = new Color(0.5f, 1f, 0.5f, 0.45f);
                Color steepColor = new Color(1f, 0.2f, 0.2f, 0.95f);
                for (int i = 0; i < probes.Count; i++)
                {
                    Probe p = probes[i];
                    WLine(p.point, p.point + p.normal * 0.3f, p.steep ? steepColor : walk);
                }
            }

            if (showColliders)
            {
                for (int i = 0; i < cols.Count && lineBudget > 0; i++)
                {
                    Collider c = cols[i];
                    if (c != null && c.enabled)
                    {
                        DrawCollider(c);
                    }
                }
            }

            GUI.matrix = savedMatrix;
            GUI.color = new Color(1f, 1f, 0.4f, 1f);
            string text = "";
            if (showColliders)
            {
                text += "Colliders: " + cols.Count + "  radius " + cColRadius.Value.ToString("0") +
                        "  [" + cColKey.Value + "] toggle  [" + cRadiusDownKey.Value + "/" + cRadiusUpKey.Value + "] radius\n" +
                        "green=solid  orange=trigger  magenta=character  cyan=mesh (bounding box only unless wireframe)\n";
            }
            if (showProbes)
            {
                text += "Probes: " + probes.Count + "  slope limit " + slopeLimit.ToString("0") +
                        "  [" + cProbeKey.Value + "] toggle  red = too steep to walk";
            }
            GUI.Label(new Rect(10f, 40f, 1100f, 60f), text);
            GUI.color = savedColor;
        }

        private void DrawCollider(Collider c)
        {
            BoxCollider box = c as BoxCollider;
            if (box != null)
            {
                DrawBox(box.transform.localToWorldMatrix, box.center, box.size, c.isTrigger ? TriggerColor : SolidColor);
                return;
            }

            SphereCollider sphere = c as SphereCollider;
            if (sphere != null)
            {
                Transform t = sphere.transform;
                Vector3 s = t.lossyScale;
                float r = sphere.radius * Mathf.Max(Mathf.Abs(s.x), Mathf.Max(Mathf.Abs(s.y), Mathf.Abs(s.z)));
                Vector3 center = t.TransformPoint(sphere.center);
                Color col = c.isTrigger ? TriggerColor : SolidColor;
                DrawCircle(center, Vector3.right, Vector3.up, r, col);
                DrawCircle(center, Vector3.up, Vector3.forward, r, col);
                DrawCircle(center, Vector3.right, Vector3.forward, r, col);
                return;
            }

            CharacterController cc = c as CharacterController;
            if (cc != null)
            {
                Transform t = cc.transform;
                Vector3 s = t.lossyScale;
                float r = cc.radius * Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.z));
                float h = cc.height * Mathf.Abs(s.y);
                DrawCapsule(t.TransformPoint(cc.center), t.up, r, h, CharColor);
                return;
            }

            CapsuleCollider cap = c as CapsuleCollider;
            if (cap != null)
            {
                Transform t = cap.transform;
                Vector3 s = t.lossyScale;
                Vector3 localAxis;
                float radiusScale;
                float heightScale;
                if (cap.direction == 0)
                {
                    localAxis = Vector3.right;
                    heightScale = Mathf.Abs(s.x);
                    radiusScale = Mathf.Max(Mathf.Abs(s.y), Mathf.Abs(s.z));
                }
                else if (cap.direction == 2)
                {
                    localAxis = Vector3.forward;
                    heightScale = Mathf.Abs(s.z);
                    radiusScale = Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.y));
                }
                else
                {
                    localAxis = Vector3.up;
                    heightScale = Mathf.Abs(s.y);
                    radiusScale = Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.z));
                }
                DrawCapsule(t.TransformPoint(cap.center), t.TransformDirection(localAxis).normalized,
                    cap.radius * radiusScale, cap.height * heightScale, c.isTrigger ? TriggerColor : SolidColor);
                return;
            }

            MeshCollider mc = c as MeshCollider;
            if (mc != null && cMeshEdges.Value && TryDrawMesh(mc, c.isTrigger ? TriggerColor : MeshColor))
            {
                return;
            }

            Bounds b = c.bounds;
            DrawBox(Matrix4x4.identity, b.center, b.size, c.isTrigger ? TriggerColor : MeshColor);
        }

        private bool TryDrawMesh(MeshCollider mc, Color col)
        {
            Mesh mesh = mc.sharedMesh;
            if (mesh == null || !mesh.isReadable)
            {
                return false;
            }

            MeshData data;
            if (!meshCache.TryGetValue(mesh, out data))
            {
                data = new MeshData();
                data.verts = mesh.vertices;
                data.tris = mesh.triangles;
                meshCache[mesh] = data;
            }

            int triCount = data.tris.Length / 3;
            if (triCount > cMeshMaxTris.Value)
            {
                return false;
            }

            Matrix4x4 m = mc.transform.localToWorldMatrix;
            for (int i = 0; i + 2 < data.tris.Length; i += 3)
            {
                Vector3 a = m.MultiplyPoint3x4(data.verts[data.tris[i]]);
                Vector3 b = m.MultiplyPoint3x4(data.verts[data.tris[i + 1]]);
                Vector3 c = m.MultiplyPoint3x4(data.verts[data.tris[i + 2]]);
                WLine(a, b, col);
                WLine(b, c, col);
                WLine(c, a, col);
            }
            return true;
        }

        private void DrawBox(Matrix4x4 m, Vector3 center, Vector3 size, Color col)
        {
            Vector3 half = size * 0.5f;
            Vector3[] p = new Vector3[8];
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = new Vector3(
                    (i & 1) == 0 ? -half.x : half.x,
                    (i & 2) == 0 ? -half.y : half.y,
                    (i & 4) == 0 ? -half.z : half.z);
                p[i] = m.MultiplyPoint3x4(center + corner);
            }
            for (int i = 0; i < 8; i++)
            {
                if ((i & 1) == 0) WLine(p[i], p[i | 1], col);
                if ((i & 2) == 0) WLine(p[i], p[i | 2], col);
                if ((i & 4) == 0) WLine(p[i], p[i | 4], col);
            }
        }

        private void DrawCircle(Vector3 center, Vector3 u, Vector3 v, float radius, Color col)
        {
            const int seg = 20;
            Vector3 prev = center + u * radius;
            for (int i = 1; i <= seg; i++)
            {
                float a = (i / (float)seg) * Mathf.PI * 2f;
                Vector3 next = center + (u * Mathf.Cos(a) + v * Mathf.Sin(a)) * radius;
                WLine(prev, next, col);
                prev = next;
            }
        }

        private void DrawCapsule(Vector3 center, Vector3 axis, float radius, float height, Color col)
        {
            float half = Mathf.Max(0f, height * 0.5f - radius);
            Vector3 p1 = center + axis * half;
            Vector3 p2 = center - axis * half;

            Vector3 u = Vector3.Cross(axis, Vector3.up);
            if (u.sqrMagnitude < 1e-4f)
            {
                u = Vector3.Cross(axis, Vector3.right);
            }
            u.Normalize();
            Vector3 v = Vector3.Cross(axis, u).normalized;

            DrawCircle(p1, u, v, radius, col);
            DrawCircle(p2, u, v, radius, col);
            DrawCircle(p1, axis, u, radius, col);
            DrawCircle(p2, axis, u, radius, col);
            DrawCircle(p1, axis, v, radius, col);
            DrawCircle(p2, axis, v, radius, col);
            WLine(p1 + u * radius, p2 + u * radius, col);
            WLine(p1 - u * radius, p2 - u * radius, col);
            WLine(p1 + v * radius, p2 + v * radius, col);
            WLine(p1 - v * radius, p2 - v * radius, col);
        }

        // World-space line with near-plane clipping, drawn through IMGUI (works with any render pipeline).
        private void WLine(Vector3 a, Vector3 b, Color col)
        {
            if (lineBudget <= 0)
            {
                return;
            }

            const float near = 0.05f;
            float za = viewCam.WorldToViewportPoint(a).z;
            float zb = viewCam.WorldToViewportPoint(b).z;
            if (za <= near && zb <= near)
            {
                return;
            }
            if (za <= near || zb <= near)
            {
                float t = (near - za) / (zb - za);
                Vector3 p = Vector3.Lerp(a, b, t);
                if (za <= near) a = p; else b = p;
            }

            Vector3 va = viewCam.WorldToViewportPoint(a);
            Vector3 vb = viewCam.WorldToViewportPoint(b);
            Vector2 sa = new Vector2(va.x * Screen.width, (1f - va.y) * Screen.height);
            Vector2 sb = new Vector2(vb.x * Screen.width, (1f - vb.y) * Screen.height);

            if ((sa.x < 0f && sb.x < 0f) || (sa.x > Screen.width && sb.x > Screen.width) ||
                (sa.y < 0f && sb.y < 0f) || (sa.y > Screen.height && sb.y > Screen.height))
            {
                return;
            }

            float dx = sb.x - sa.x;
            float dy = sb.y - sa.y;
            float len = Mathf.Sqrt(dx * dx + dy * dy);
            if (len < 0.5f || len > 6000f)
            {
                return;
            }

            lineBudget--;
            Matrix4x4 saved = GUI.matrix;
            GUI.color = col;
            GUIUtility.RotateAroundPivot(Mathf.Atan2(dy, dx) * Mathf.Rad2Deg, sa);
            GUI.DrawTexture(new Rect(sa.x, sa.y - 0.75f, len, 1.5f), whiteTex);
            GUI.matrix = saved;
        }
    }
}
