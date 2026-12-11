using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace UltrakillESP
{
    /// <summary>
    /// Enemy Visibility ESP - read-only overlay for Unity Mono builds of ULTRAKILL.
    ///
    /// The projection uses Camera.WorldToViewportPoint (normalized coordinates) instead of
    /// WorldToScreenPoint, because the game can render the 3D world into a downscaled
    /// RenderTexture whose camera.pixelWidth/Height differ from Screen.width/height.
    /// IMGUI draws in Screen space with a top-left origin, hence the 1f - vp.y flip and the
    /// GUI.matrix inverse conversion.
    ///
    /// Game paths are supplied by the ULTRAKILL_DIR MSBuild property at build time; no
    /// machine-specific paths are embedded in this source.
    /// </summary>
    [BepInPlugin("com.ssn303.ultrakill.enemyvisibilityesp", "Enemy Visibility ESP", "1.1.0")]
    public sealed class EnemyVisibilityEsp : BaseUnityPlugin
    {
        private ConfigEntry<KeyboardShortcut> _toggleKey;
        private ConfigEntry<bool> _showDebug;
        private ConfigEntry<string> _enemyColorHex;
        private ConfigEntry<string> _bossColorHex;
        private ConfigEntry<bool> _showWeakPointDot;
        private ConfigEntry<float> _boxThickness;

        private Color _enemyColor;
        private Color _bossColor;
        private readonly Color _shadow = new Color(0f, 0f, 0f, 0.85f);

        private Texture2D _pixel;      // one cached 1x1 white texture, never per-frame
        private GUIStyle _labelStyle;
        private bool _enabled = true;

        private static Color ParseColor(string hex, Color fallback)
        {
            return ColorUtility.TryParseHtmlString(hex, out Color parsed) ? parsed : fallback;
        }

        private void Awake()
        {
            // BepInEx's manager GameObject is destroyed on level load in some Unity builds.
            DontDestroyOnLoad(gameObject);

            _toggleKey = Config.Bind("Controls", "ToggleKey",
                new KeyboardShortcut(KeyCode.Insert), "Toggle the ESP overlay.");
            _showDebug = Config.Bind("Debug", "ShowDebugHud", false,
                "Show live diagnostics (tracker/camera state and resolutions).");
            _enemyColorHex = Config.Bind("Visuals", "EnemyColor", "#19F2FF",
                "Normal enemy box/label colour as an HTML hex string.");
            _bossColorHex = Config.Bind("Visuals", "BossColor", "#FFD919",
                "Boss box/label colour as an HTML hex string.");
            _showWeakPointDot = Config.Bind("Visuals", "ShowWeakPointDot", true,
                "Draw a bright dot at EnemyIdentifier.weakPoint.");
            _boxThickness = Config.Bind("Visuals", "BoxThickness", 2f,
                "Thickness in pixels of the 2D box outline.");

            RefreshColors();
            _enemyColorHex.SettingChanged += (_, __) => RefreshColors();
            _bossColorHex.SettingChanged += (_, __) => RefreshColors();

            _pixel = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            _pixel.SetPixel(0, 0, Color.white);
            _pixel.Apply();
            _pixel.hideFlags = HideFlags.DontSave;

            Logger.LogInfo("Enemy Visibility ESP loaded. Press " + _toggleKey.Value.MainKey + " to toggle.");
        }

        private void RefreshColors()
        {
            _enemyColor = ParseColor(_enemyColorHex.Value, new Color(0.10f, 0.95f, 1f, 1f));
            _bossColor = ParseColor(_bossColorHex.Value, new Color(1f, 0.85f, 0.10f, 1f));
        }

        private void OnDestroy()
        {
            if (_pixel != null)
                Destroy(_pixel);
        }

        private void OnGUI()
        {
            Event current = Event.current;
            if (current.type == EventType.KeyDown && current.keyCode == _toggleKey.Value.MainKey)
            {
                _enabled = !_enabled;
                current.Use();
                Logger.LogInfo("Enemy Visibility ESP " + (_enabled ? "enabled" : "disabled"));
            }

            if (_pixel == null)
                return;

            if (_labelStyle == null)
            {
                _labelStyle = new GUIStyle(GUI.skin.label); // GUI.skin is only valid inside OnGUI
                _labelStyle.fontSize = 12;
                _labelStyle.normal.textColor = Color.white;
                _labelStyle.clipping = TextClipping.Clip;
            }

            EnemyTracker tracker = null;
            Camera cam = null;
            List<EnemyIdentifier> enemies = null;
            string trackerState = "null";
            string camState = "null";
            int enemyCount = 0;

            if (_enabled)
            {
                // The game's own accessor; never instantiate managers from a menu.
                EnemyTracker t;
                if (MonoSingleton<EnemyTracker>.TryGetInstance(out t) && t != null)
                {
                    tracker = t;
                    trackerState = "ok";
                    enemies = tracker.GetCurrentEnemies();
                    if (enemies != null)
                        enemyCount = enemies.Count;
                }

                CameraController controller;
                if (MonoSingleton<CameraController>.TryGetInstance(out controller) && controller != null)
                {
                    cam = controller.cam != null ? controller.cam : Camera.main;
                    camState = cam != null ? "ok" : "null";
                }
                else
                {
                    cam = Camera.main;
                    camState = cam != null ? "fallback" : "null";
                }
            }

            string status = !_enabled
                ? "Enemy ESP: OFF [" + _toggleKey.Value.MainKey + "]"
                : _showDebug.Value
                    ? "ESP: ON | Tracker: " + trackerState + " | Cam: " + camState
                      + " | Enemies: " + enemyCount
                      + " | Cam: " + (cam != null ? cam.name : "-")
                      + " (" + (cam != null ? cam.pixelWidth + "x" + cam.pixelHeight : "-x-") + ")"
                      + " | Scr: " + Screen.width + "x" + Screen.height
                    : "Enemy ESP: ON [" + _toggleKey.Value.MainKey + "] | Enemies: " + enemyCount;
            DrawLabel(new Rect(10f, 10f, 680f, 20f), status, _enemyColor);

            if (!_enabled || tracker == null || cam == null || enemies == null)
                return;

            float screenW = Screen.width;
            float screenH = Screen.height;

            for (int i = 0; i < enemies.Count; i++)
            {
                EnemyIdentifier enemy = enemies[i];
                if (enemy == null || enemy.Dead)
                    continue;

                Vector3 world = enemy.overrideCenter != null
                    ? enemy.overrideCenter.position
                    : enemy.transform.position;

                Vector2 centerGui;
                if (!ProjectGui(cam, world, out centerGui))
                    continue;

                float distance = Vector3.Distance(cam.transform.position, world);
                Collider col = enemy.GetComponentInChildren<Collider>();
                Rect box;
                if (col == null || !ProjectBounds(cam, col.bounds, out box))
                {
                    float focal = screenH / (2f * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad));
                    float h = Mathf.Clamp(focal * 2f / Mathf.Max(distance, 0.1f), 16f, screenH);
                    box = new Rect(centerGui.x - h * 0.275f, centerGui.y - h * 0.5f, h * 0.55f, h);
                }

                if (box.xMax < -100f || box.xMin > screenW + 100f ||
                    box.yMax < -100f || box.yMin > screenH + 100f)
                    continue;

                Color color = enemy.isBoss ? _bossColor : _enemyColor;
                DrawOutline(box, color);

                string name = string.IsNullOrEmpty(enemy.FullName)
                    ? enemy.enemyType.ToString()
                    : enemy.FullName;
                string text = (enemy.isBoss ? "[BOSS] " : string.Empty)
                    + name + "  " + enemy.Health.ToString("0") + " HP  "
                    + distance.ToString("0.0") + "m";

                Rect label = new Rect(box.x, box.y - 18f, Mathf.Max(box.width, 260f), 18f);
                GUI.color = _shadow;
                GUI.Label(new Rect(label.x + 1f, label.y + 1f, label.width, label.height), text, _labelStyle);
                GUI.color = color;
                GUI.Label(label, text, _labelStyle);
                GUI.color = Color.white;

                if (_showWeakPointDot.Value && enemy.weakPoint != null)
                {
                    Vector2 wp;
                    if (ProjectGui(cam, enemy.weakPoint.transform.position, out wp))
                    {
                        GUI.color = color;
                        GUI.DrawTexture(new Rect(wp.x - 5f, wp.y - 5f, 10f, 10f), _pixel);
                        GUI.color = Color.white;
                        GUI.DrawTexture(new Rect(wp.x - 2f, wp.y - 2f, 4f, 4f), _pixel);
                        GUI.color = Color.white;
                    }
                }
            }
        }

        /// <summary>Normalized viewport projection, then screen pixels, then GUI space.</summary>
        private static bool ProjectGui(Camera cam, Vector3 world, out Vector2 gui)
        {
            Vector3 vp = cam.WorldToViewportPoint(world);
            if (vp.z <= 0f)
            {
                gui = Vector2.zero;
                return false;
            }
            float sx = vp.x * Screen.width;
            float sy = (1f - vp.y) * Screen.height; // viewport is bottom-up, IMGUI top-down
            Vector3 p = GUI.matrix.inverse.MultiplyPoint3x4(new Vector3(sx, sy, 0f));
            gui = new Vector2(p.x, p.y);
            return true;
        }

        /// <summary>Enclose all 8 projected corners of a world-space Collider.bounds AABB.</summary>
        private static bool ProjectBounds(Camera cam, Bounds bounds, out Rect rect)
        {
            Vector3 c = bounds.center;
            Vector3 e = bounds.extents;
            bool any = false;
            float minX = 0f, minY = 0f, maxX = 0f, maxY = 0f;

            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = new Vector3(
                    c.x + ((i & 1) == 0 ? -e.x : e.x),
                    c.y + ((i & 2) == 0 ? -e.y : e.y),
                    c.z + ((i & 4) == 0 ? -e.z : e.z));
                Vector2 p;
                if (!ProjectGui(cam, corner, out p))
                    continue;
                if (!any)
                {
                    minX = maxX = p.x;
                    minY = maxY = p.y;
                    any = true;
                }
                else
                {
                    minX = Mathf.Min(minX, p.x);
                    minY = Mathf.Min(minY, p.y);
                    maxX = Mathf.Max(maxX, p.x);
                    maxY = Mathf.Max(maxY, p.y);
                }
            }

            if (!any)
            {
                rect = new Rect();
                return false;
            }
            rect = new Rect(minX, minY, Mathf.Max(maxX - minX, 10f), Mathf.Max(maxY - minY, 10f));
            return true;
        }

        private void DrawLabel(Rect r, string text, Color color)
        {
            GUI.color = _shadow;
            GUI.Label(new Rect(r.x + 1f, r.y + 1f, r.width, r.height), text, _labelStyle);
            GUI.color = color;
            GUI.Label(r, text, _labelStyle);
            GUI.color = Color.white;
        }

        private void DrawOutline(Rect r, Color color)
        {
            float t = Mathf.Max(1f, _boxThickness.Value);
            GUI.color = color;
            GUI.DrawTexture(new Rect(r.x, r.y, r.width, t), _pixel);
            GUI.DrawTexture(new Rect(r.x, r.yMax - t, r.width, t), _pixel);
            GUI.DrawTexture(new Rect(r.x, r.y, t, r.height), _pixel);
            GUI.DrawTexture(new Rect(r.xMax - t, r.y, t, r.height), _pixel);
            GUI.color = Color.white;
        }
    }
}
