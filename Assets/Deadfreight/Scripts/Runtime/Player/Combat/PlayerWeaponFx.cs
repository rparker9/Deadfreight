using UnityEngine;
using Deadfreight.Audio;
using Deadfreight.Combat;

namespace Deadfreight.Player
{
    /// <summary>
    /// What a shot looks and sounds like: muzzle flash, gunshot, tracers, impacts, and the reload sound.
    /// Runs on every machine.
    /// Driven by PlayerWeapon's events; nothing here affects where shots go or what they hit.
    ///
    /// Also tracks the spawned gun models' muzzles (the views report them), so it knows where shots
    /// appear to come from: your first-person gun for you, the body's gun for everyone else.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(PlayerWeapon))]
    public sealed class PlayerWeaponFx : MonoBehaviour
    {
        private PlayerWeapon _weapon;

        private Transform _viewMuzzle;
        private Transform _viewMuzzleWorld;   // where your gun's muzzle appears in the world (see WeaponViewFirstPerson)
        private Transform _bodyMuzzle;

        private void Awake() => _weapon = GetComponent<PlayerWeapon>();

        private void OnEnable()
        {
            _weapon.Fired += OnFired;
            _weapon.HitscanShot += OnHitscanShot;
            _weapon.ReloadStarted += OnReloadStarted;
        }

        private void OnDisable()
        {
            _weapon.Fired -= OnFired;
            _weapon.HitscanShot -= OnHitscanShot;
            _weapon.ReloadStarted -= OnReloadStarted;
        }

        // ============================================================
        // MUZZLES (reported by the views)
        // ============================================================

        /// <summary>Called by the views: the spawned gun model's muzzle (first person for you, body for others).</summary>
        /// <param name="worldPoint">
        /// First person only: a point that tracks where the muzzle appears in the world. Needed when the gun
        /// is drawn by its own camera at the origin, so its real position isn't where you see it.
        /// </param>
        public void SetModelMuzzle(Transform modelMuzzle, bool firstPerson, Transform worldPoint = null)
        {
            if (modelMuzzle == null) return;
            if (firstPerson)
            {
                _viewMuzzle = modelMuzzle;
                _viewMuzzleWorld = worldPoint;
            }
            else
            {
                _bodyMuzzle = modelMuzzle;
            }
        }

        /// <summary>Where shots visually start on this machine. Falls back to the eye before a gun has spawned.</summary>
        public Vector3 MuzzlePosition
        {
            get
            {
                if (_weapon.IsOwner && _viewMuzzleWorld != null) return _viewMuzzleWorld.position;
                return MuzzleTransform != null ? MuzzleTransform.position : _weapon.EyePosition;
            }
        }

        /// <summary>
        /// The muzzle point this machine shows shots from (null until a gun model has spawned).
        /// Yours is the first-person gun's, or your body's gun in true first person (no first-person gun).
        /// </summary>
        private Transform MuzzleTransform => _weapon.IsOwner && _viewMuzzle != null ? _viewMuzzle : _bodyMuzzle;

        // ============================================================
        // EFFECTS
        // ============================================================

        private void OnFired()
        {
            PlayMuzzleFlash();
            PlayFromGun(_weapon.Weapon != null ? _weapon.Weapon.fireSound : null);
        }

        // ---- Reload sounds ----
        private const float NotReloading = 2f;
        private float _lastReloadProgress = NotReloading;   // progress already played up to; NotReloading = idle

        private void OnReloadStarted() => _lastReloadProgress = -1f;   // so a cue at 0 plays too

        /// <summary>Each reload cue plays as the reload's progress passes its point. Stops if the reload does.</summary>
        private void Update()
        {
            if (_lastReloadProgress == NotReloading) return;

            WeaponDefinition def = _weapon.Weapon;
            if (def == null || !_weapon.IsReloadingShown)
            {
                _lastReloadProgress = NotReloading;
                return;
            }

            float progress = _weapon.ReloadProgress;
            foreach (WeaponDefinition.ReloadCue cue in def.reloadSounds)
                if (cue.at > _lastReloadProgress && cue.at <= progress)
                    PlayFromGun(cue.sound);
            _lastReloadProgress = progress;
        }

        private void OnHitscanShot(ShotHit[] hits)
        {
            WeaponDefinition def = _weapon.Weapon;
            if (def == null) return;   // switched away before the shot arrived
            Vector3 from = MuzzlePosition;

            for (int i = 0; i < hits.Length; i++)
            {
                if (def.tracerPrefab != null)
                    Instantiate(def.tracerPrefab).Init(from, hits[i].Point);

                if (!hits[i].HitSurface) 
                    continue;

                if (def.impactPrefab != null)
                    Destroy(Instantiate(def.impactPrefab, hits[i].Point, Quaternion.LookRotation(hits[i].Normal)), 3f);
                if (def.impactSound != null)
                    AudioService.PlayAt(def.impactSound, hits[i].Point);
            }
        }

        /// <summary>
        /// A sound from the gun (shot, reload). Yours play in 2D, in your head: your gun is drawn at the world
        /// origin by its own camera, so its muzzle isn't where the sound should come from. Everyone else's play
        /// in 3D at the muzzle you see.
        /// </summary>
        private void PlayFromGun(SoundDef sound)
        {
            if (sound == null) return;   // WeaponDefinition warns about missing sounds

            if (_weapon.IsOwner) AudioService.Play2D(sound);
            else AudioService.PlayAt(sound, MuzzlePosition);
        }

        /// <summary>
        /// One flash per shot (not per pellet), parented to the muzzle so it points down the barrel
        /// and stays on the gun while it plays. Make the flash prefab face +Z.
        /// </summary>
        private void PlayMuzzleFlash()
        {
            GameObject prefab = _weapon.Weapon != null ? _weapon.Weapon.muzzleFlashPrefab : null;
            if (prefab == null) return;

            Transform at = MuzzleTransform;
            GameObject flash;
            if (at != null)
            {
                flash = Instantiate(prefab, at.position, at.rotation, at);
                // Same layer as the gun, so a first-person flash is drawn by the gun's own camera.
                foreach (var t in flash.GetComponentsInChildren<Transform>(true))
                    t.gameObject.layer = at.gameObject.layer;
            }
            else
            {
                flash = Instantiate(prefab, MuzzlePosition, Quaternion.LookRotation(transform.forward));
            }
            Destroy(flash, 3f);
        }
    }
}
