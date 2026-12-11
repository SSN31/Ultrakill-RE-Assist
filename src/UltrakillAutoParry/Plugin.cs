using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace UltrakillAutoParry
{
    /// <summary>
    /// Auto-Parry - calls the game's own parry entry points when its verified gates pass.
    ///
    /// REA-verified facts (see README "Reverse Engineering Notes"):
    ///   * Punch.Update requires ready, !shopping, fistCooldown &lt;= 0, punchStamina &gt;= 1,
    ///     FistControl.activated, then calls the public PunchStart.
    ///   * Punch.ppz and ProjectileParryZone.projs are private; ppz is lazily resolved from
    ///     the parent of the punch transform, and projs is a layer-14 trigger list.
    ///   * Punch.TryParryProjectile is private; its bool argument is never read.
    ///   * Enemy.parryable lives on Enemy; SpiderBody is not an Enemy and has its own flag.
    ///
    /// Game paths are supplied at build time; no machine-specific paths are embedded here.
    /// </summary>
    [BepInPlugin("com.ssn303.ultrakill.autoparry", "Ultrakill Auto-Parry", "1.1.0")]
    public sealed class AutoParryPlugin : BaseUnityPlugin
    {
        private ConfigEntry<KeyboardShortcut> _toggleKey;
        private ConfigEntry<bool> _showDebug;
        private ConfigEntry<float> _projectileReach;
        private ConfigEntry<float> _meleeReach;
        private ConfigEntry<float> _triggerInterval;

        private const float StaminaRequired = 1f;   // game constant, not cooldownCost
        private const float StaminaMax = 2f;        // WeaponCharges.Charge regenerates toward 2
        private const float ProjectileRescanInterval = 0.25f;

        private readonly Color _color = new Color(1f, 0.85f, 0.10f, 1f);
        private readonly Color _shadow = new Color(0f, 0f, 0f, 0.85f);

        private bool _enabled = true;
        private bool _reflectionOk = true;
        private int _triggers;
        private int _zoneProjs;
        private float _lastTriggerTime = -999f;
        private float _nextProjectileScan;
        private string _feedbackerState = "busy";
        private string _zoneState = "null";
        private string _lastSkip = "init";

        private bool _ready;
        private float _cooldown;
        private float _stamina = -1f;
        private string _arm = "none";

        private GUIStyle _labelStyle;
        private ProjectileParryZone _cachedZone;
        private Projectile[] _cachedProjectiles = new Projectile[0];

        private FieldInfo _ppzField;
        private FieldInfo _projsField;
        private FieldInfo _projectileActiveField;
        private FieldInfo _shoppingField;
        private MethodInfo _tryParryProjectileMethod;
        private FieldInfo _spiderParryableField;

        private void Awake()
        {
            DontDestroyOnLoad(gameObject);

            _toggleKey = Config.Bind("Controls", "ToggleKey",
                new KeyboardShortcut(KeyCode.F2), "Toggle auto-parry.");
            _showDebug = Config.Bind("Debug", "ShowDebugHud", false,
                "Show live diagnostics (PPZ, projectile count, last skip reason).");
            _projectileReach = Config.Bind("Parry", "ProjectileReach", 5f,
                "Maximum distance in metres for a projectile parry attempt.");
            _meleeReach = Config.Bind("Parry", "MeleeReach", 4.25f,
                "Maximum distance in metres for a melee parry window.");
            _triggerInterval = Config.Bind("Parry", "TriggerInterval", 0.20f,
                "Minimum seconds between two automatic parry attempts.");

            const BindingFlags f = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            _ppzField = typeof(Punch).GetField("ppz", f);
            _projsField = typeof(ProjectileParryZone).GetField("projs", f);
            _projectileActiveField = typeof(Projectile).GetField("active", f);
            _shoppingField = typeof(Punch).GetField("shopping", f);
            _tryParryProjectileMethod = typeof(Punch).GetMethod("TryParryProjectile", f);
            _spiderParryableField = typeof(SpiderBody).GetField("parryable", f);

            CheckMember(_ppzField != null, "Punch.ppz (private field)");
            CheckMember(_projsField != null, "ProjectileParryZone.projs (private field)");
            CheckMember(_projectileActiveField != null, "Projectile.active (private field)");
            CheckMember(_shoppingField != null, "Punch.shopping (private field)");
            CheckMember(_tryParryProjectileMethod != null, "Punch.TryParryProjectile (private method)");
            CheckMember(_spiderParryableField != null, "SpiderBody.parryable (private field)");

            Logger.LogInfo("Ultrakill Auto-Parry loaded. Press " + _toggleKey.Value.MainKey + " to toggle.");
            if (!_reflectionOk)
                Logger.LogError("Auto-Parry reflection is incomplete; see null-member errors above. Parry disabled.");
        }

        private void CheckMember(bool ok, string name)
        {
            if (ok) return;
            _reflectionOk = false;
            Logger.LogError("Auto-Parry: reflection lookup FAILED for " + name + " - check game assembly version.");
        }

        private void OnGUI()
        {
            Event current = Event.current;
            if (current.type == EventType.KeyDown && current.keyCode == _toggleKey.Value.MainKey)
            {
                _enabled = !_enabled;
                current.Use();
                Logger.LogInfo("Ultrakill Auto-Parry " + (_enabled ? "enabled" : "disabled"));
            }

            if (_labelStyle == null)
            {
                _labelStyle = new GUIStyle(GUI.skin.label);
                _labelStyle.fontSize = 12;
                _labelStyle.normal.textColor = Color.white;
                _labelStyle.clipping = TextClipping.Clip;
            }

            KeyCode key = _toggleKey.Value.MainKey;
            string line1 = !_enabled
                ? "Auto-Parry: OFF [" + key + "]"
                : _showDebug.Value
                    ? "Auto-Parry: ON [" + key + "] | Feedbacker: " + _feedbackerState
                      + " | PPZ: " + _zoneState + " | ZoneProjs: " + _zoneProjs
                      + " | Triggers: " + _triggers
                    : "Auto-Parry: ON [" + key + "] | Triggers: " + _triggers;
            DrawLabel(new Rect(10f, 36f, 680f, 20f), line1);

            if (_enabled && _showDebug.Value)
            {
                string line2 = "ready=" + (_ready ? "T" : "F")
                    + " cd=" + _cooldown.ToString("0.00")
                    + " stam=" + _stamina.ToString("0.00") + "/" + StaminaMax.ToString("0.00")
                    + " arm=" + _arm + " | LastSkip=" + _lastSkip;
                DrawLabel(new Rect(10f, 56f, 680f, 20f), line2);
            }
        }

        private void DrawLabel(Rect r, string text)
        {
            GUI.color = _shadow;
            GUI.Label(new Rect(r.x + 1f, r.y + 1f, r.width, r.height), text, _labelStyle);
            GUI.color = _color;
            GUI.Label(r, text, _labelStyle);
            GUI.color = Color.white;
        }

        private void Update()
        {
            if (!_enabled) { _lastSkip = "disabled"; return; }
            if (!_reflectionOk) { _lastSkip = "reflection-missing"; return; }
            if (Time.time - _lastTriggerTime < _triggerInterval.Value) return;

            CameraController controller;
            if (!MonoSingleton<CameraController>.TryGetInstance(out controller) || controller == null)
            { _lastSkip = "no-controller"; return; }
            Camera cam = controller.cam != null ? controller.cam : Camera.main;
            if (cam == null) { _lastSkip = "no-camera"; return; }

            FistControl fists;
            if (!MonoSingleton<FistControl>.TryGetInstance(out fists) || fists == null)
            { _lastSkip = "no-fists"; return; }

            WeaponCharges charges;
            if (!MonoSingleton<WeaponCharges>.TryGetInstance(out charges) || charges == null)
            { _lastSkip = "no-charges"; return; }

            Punch punch = fists.currentPunch;
            _arm = punch != null ? punch.type.ToString() : "none";
            _ready = punch != null && punch.ready;
            _cooldown = fists.fistCooldown;
            _stamina = charges.punchStamina;

            // Mirror Punch.Update's gate in its own order.
            if (punch == null) { _feedbackerState = "busy"; _lastSkip = "no-current-punch"; return; }
            if (punch.type != FistType.Standard) { _feedbackerState = "busy"; _lastSkip = "arm-not-standard"; return; }
            if (!_ready) { _feedbackerState = "busy"; _lastSkip = "not-ready"; return; }
            if (Convert.ToBoolean(_shoppingField.GetValue(punch))) { _feedbackerState = "busy"; _lastSkip = "shopping"; return; }
            if (!fists.activated) { _feedbackerState = "busy"; _lastSkip = "fists-inactive"; return; }
            if (_cooldown > 0f) { _feedbackerState = "busy"; _lastSkip = "cooldown"; return; }
            if (_stamina < StaminaRequired) { _feedbackerState = "busy"; _lastSkip = "stamina"; return; }
            _feedbackerState = "ok";

            Vector3 origin = controller.GetDefaultPos();
            if (TryProjectileParry(punch, origin))
            {
                _lastSkip = "-";
                RegisterTrigger();
                return;
            }
            if (TryMeleeParry(punch, origin))
            {
                _lastSkip = "-";
                RegisterTrigger();
                return;
            }
            _lastSkip = "no-target";
        }

        private ProjectileParryZone GetZone(Punch punch)
        {
            if (_cachedZone != null) return _cachedZone;
            ProjectileParryZone zone = _ppzField.GetValue(punch) as ProjectileParryZone;
            if (zone == null && punch.transform.parent != null)
                zone = punch.transform.parent.GetComponentInChildren<ProjectileParryZone>(true);
            if (zone == null)
                zone = punch.GetComponentInChildren<ProjectileParryZone>(true);
            _cachedZone = zone;
            _zoneState = zone != null ? "ok" : "null";
            return zone;
        }

        private bool TryProjectileParry(Punch punch, Vector3 origin)
        {
            ProjectileParryZone zone = GetZone(punch);
            List<GameObject> projs = zone != null ? _projsField.GetValue(zone) as List<GameObject> : null;
            _zoneProjs = projs != null ? projs.Count : 0;

            if (projs != null)
            {
                for (int i = 0; i < projs.Count; i++)
                {
                    GameObject go = projs[i];
                    if (go == null || !go.activeInHierarchy)
                        continue;
                    if (Vector3.Distance(origin, go.transform.position) > _projectileReach.Value)
                        continue;
                    Projectile proj = go.GetComponent<Projectile>();
                    if (proj == null || !IsParryableProjectile(proj))
                        continue;
                    if (InvokeTryParry(punch, go.transform))
                        return true;
                }
            }

            if (Time.time >= _nextProjectileScan)
            {
                _nextProjectileScan = Time.time + ProjectileRescanInterval;
                _cachedProjectiles = UnityEngine.Object.FindObjectsByType<Projectile>(FindObjectsSortMode.None);
            }
            for (int i = 0; i < _cachedProjectiles.Length; i++)
            {
                Projectile proj = _cachedProjectiles[i];
                if (proj == null || !IsParryableProjectile(proj))
                    continue;
                if (Vector3.Distance(origin, proj.transform.position) > _projectileReach.Value)
                    continue;
                if (InvokeTryParry(punch, proj.transform))
                    return true;
            }

            _lastSkip = projs == null ? "zone-or-projs-missing" : "no-projectile-in-reach";
            return false;
        }

        private bool IsParryableProjectile(Projectile proj)
        {
            if (!Convert.ToBoolean(_projectileActiveField.GetValue(proj)))
                return false;
            return !proj.unparryable && !proj.undeflectable && !proj.parried && !proj.playerBullet;
        }

        private bool InvokeTryParry(Punch punch, Transform target)
        {
            object result = _tryParryProjectileMethod.Invoke(punch, new object[] { target, false });
            return result is bool && (bool)result;
        }

        private bool TryMeleeParry(Punch punch, Vector3 origin)
        {
            EnemyTracker tracker;
            if (!MonoSingleton<EnemyTracker>.TryGetInstance(out tracker) || tracker == null)
                return false;
            List<EnemyIdentifier> enemies = tracker.GetCurrentEnemies();
            if (enemies == null) return false;

            for (int i = 0; i < enemies.Count; i++)
            {
                EnemyIdentifier eid = enemies[i];
                if (eid == null || eid.Dead) continue;

                Enemy enemy = eid.GetComponentInChildren<Enemy>();
                bool parryable = enemy != null && (enemy.parryable || enemy.partiallyParryable);
                if (!parryable)
                {
                    SpiderBody spider = eid.GetComponentInChildren<SpiderBody>();
                    if (spider != null && Convert.ToBoolean(_spiderParryableField.GetValue(spider)))
                        parryable = true;
                }
                if (!parryable) continue;

                if (enemy != null && enemy.parryables != null && enemy.parryables.Count > 0)
                {
                    for (int j = 0; j < enemy.parryables.Count; j++)
                    {
                        Transform t = enemy.parryables[j];
                        if (t != null && Vector3.Distance(origin, t.position) <= _meleeReach.Value)
                        { punch.PunchStart(); return true; }
                    }
                    continue;
                }

                Vector3 point = eid.overrideCenter != null ? eid.overrideCenter.position : eid.transform.position;
                if (Vector3.Distance(origin, point) <= _meleeReach.Value)
                { punch.PunchStart(); return true; }
            }
            return false;
        }

        private void RegisterTrigger()
        {
            _triggers++;
            _lastTriggerTime = Time.time;
        }
    }
}
