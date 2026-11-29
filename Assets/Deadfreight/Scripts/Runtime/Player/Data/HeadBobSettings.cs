using System;
using UnityEngine;
using Deadfreight.Core;

namespace Deadfreight.Player
{
    /// <summary>
    /// How the first-person camera moves with your body: footstep bob, a tilt when strafing,
    /// a dip when you land, and slow breathing while still. Used by PlayerHeadBob (owner only, cosmetic).
    /// </summary>
    [CreateAssetMenu(menuName = "Deadfreight/Head Bob Settings")]
    public sealed class HeadBobSettings : ScriptableObject
    {
        /// <summary>
        /// One gait's bob. Faster movement mostly means a bigger bob, not a much faster one:
        /// stride length grows with speed far more than step rate does.
        /// </summary>
        [Serializable]
        public struct Gait
        {
            [Tooltip("Footsteps per second (one dip per step, one side-to-side sway per two steps)")]
            public float stepsPerSecond;
            [Tooltip("Up/down")]
            [Unit("m")] public float vertical;
            [Tooltip("Side to side")]
            [Unit("m")] public float horizontal;
            [Tooltip("Tilt with each step")]
            [Unit("°")] public float roll;

            public static Gait Lerp(Gait a, Gait b, float t) => new()
            {
                stepsPerSecond = Mathf.Lerp(a.stepsPerSecond, b.stepsPerSecond, t),
                vertical = Mathf.Lerp(a.vertical, b.vertical, t),
                horizontal = Mathf.Lerp(a.horizontal, b.horizontal, t),
                roll = Mathf.Lerp(a.roll, b.roll, t),
            };
        }

        [Header("Footsteps (per gait, blended by speed)")]
        public Gait walk = new() { stepsPerSecond = 1.8f, vertical = 0.025f, horizontal = 0.015f, roll = 0.4f };
        public Gait run = new() { stepsPerSecond = 2.4f, vertical = 0.040f, horizontal = 0.025f, roll = 0.7f };
        public Gait sprint = new() { stepsPerSecond = 2.9f, vertical = 0.055f, horizontal = 0.035f, roll = 1.2f };
        [Tooltip("Used instead of the above while crouching")]
        public Gait crouch = new() { stepsPerSecond = 1.4f, vertical = 0.015f, horizontal = 0.012f, roll = 0.3f };

        [Tooltip("Bob size when moving sideways, as a fraction of normal")]
        [Range(0f, 1f)] public float strafeScale = 0.75f;
        [Tooltip("Bob size when moving backwards, as a fraction of normal")]
        [Range(0f, 1f)] public float backwardScale = 0.6f;
        [Tooltip("How fast the bob fades in when you start moving and out when you stop or leave the ground (per second)")]
        [Min(0f)] public float fadeSpeed = 5f;
        [Tooltip("How quickly the camera follows the bob. Lower = softer, more floaty.")]
        [Min(0f)] public float smoothing = 14f;

        [Header("Strafe Tilt")]
        [Tooltip("Camera roll while moving sideways (leans away from the direction you move)")]
        [Unit("°")] public float strafeRoll = 1.5f;
        [Tooltip("How quickly the tilt follows your input")]
        [Min(0f)] public float strafeRollSmoothing = 6f;

        [Header("Landing")]
        [Tooltip("Falling slower than this on landing causes no dip (a normal step down)")]
        [Unit("m/s")][Min(0f)] public float minLandingSpeed = 2.5f;
        [Tooltip("Dip depth per m/s of fall speed above the minimum")]
        [Unit("m")][Min(0f)] public float dipPerSpeed = 0.015f;
        [Tooltip("Deepest dip, for very hard landings")]
        [Unit("m")][Min(0f)] public float maxDip = 0.15f;
        [Tooltip("The view nods down by this much at the deepest dip")]
        [Unit("°")] public float pitchAtMaxDip = 4f;
        [Unit("s")][Min(0.01f)] public float landingDuration = 0.4f;
        [Tooltip("Shape of the dip over its duration: 0 = no dip, 1 = full dip. Should start and end at 0.")]
        public AnimationCurve landingCurve = new(
            new Keyframe(0f, 0f, 0f, 12f), new Keyframe(0.15f, 1f), new Keyframe(1f, 0f, 0f, 0f));

        [Header("Idle Breathing")]
        [Tooltip("Slow drift of the view while standing still (fades out as you move). 0 = off.")]
        [Unit("m")][Min(0f)] public float breathingAmount = 0.004f;
        [Tooltip("Same drift as a small rotation")]
        [Unit("°")][Min(0f)] public float breathingRotation = 0.3f;
        [Tooltip("How fast the drift wanders")]
        [Min(0f)] public float breathingSpeed = 0.35f;

        /// <summary>The footstep bob for a gait (0 still, 1 walk, 2 run, 3 sprint, blended in between).</summary>
        public Gait ForGait(float gait) =>
            gait <= 1f ? walk
          : gait <= 2f ? Gait.Lerp(walk, run, gait - 1f)
          : Gait.Lerp(run, sprint, gait - 2f);
    }
}
