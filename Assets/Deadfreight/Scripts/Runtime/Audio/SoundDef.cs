using UnityEngine;
using UnityEngine.Audio;
using Deadfreight.Core;

namespace Deadfreight.Audio
{
    /// <summary>
    /// One sound effect: the clips to pick from, how loud and how high, which mixer group it plays through,
    /// and how it carries in 3D. Code plays it with AudioService; all tuning happens on the asset.
    /// </summary>
    [CreateAssetMenu(menuName = "Deadfreight/Sound")]
    public sealed class SoundDef : ScriptableObject
    {
        [Tooltip("One is picked at random each time, never the same one twice in a row.")]
        [SerializeField] private AudioClip[] clips = new AudioClip[0];
        [Tooltip("Mixer group this plays through, e.g. SFX/Weapons. Required.")]
        [SerializeField] private AudioMixerGroup output;

        [Header("Variation (picked per play)")]
        [SerializeField, Range(0f, 1f)] private float volumeMin = 0.9f;
        [SerializeField, Range(0f, 1f)] private float volumeMax = 1f;
        [SerializeField, Range(0.1f, 3f)] private float pitchMin = 0.95f;
        [SerializeField, Range(0.1f, 3f)] private float pitchMax = 1.05f;

        [Header("3D (when played at a position)")]
        [Tooltip("Full volume within this distance.")]
        [Unit("m")][SerializeField, Min(0.01f)] private float minDistance = 2f;
        [Tooltip("Logarithmic: fades like real sound and stops fading here. Linear: silent here.")]
        [Unit("m")][SerializeField, Min(0.1f)] private float maxDistance = 60f;
        [SerializeField] private AudioRolloffMode rolloff = AudioRolloffMode.Logarithmic;

        [System.NonSerialized] private int _last = -1;

        /// <summary>Sets a source up to play this once. False (with an error) if the asset isn't set up.</summary>
        internal bool Apply(AudioSource source, bool spatial)
        {
            if (clips.Length == 0) { Debug.LogError($"[SoundDef] {name}: no clips.", this); return false; }
            if (output == null) { Debug.LogError($"[SoundDef] {name}: no Output mixer group.", this); return false; }

            AudioClip clip = PickClip();
            if (clip == null) { Debug.LogError($"[SoundDef] {name}: a clip slot is empty.", this); return false; }

            source.clip = clip;
            source.outputAudioMixerGroup = output;
            source.volume = Random.Range(volumeMin, volumeMax);
            source.pitch = Random.Range(pitchMin, pitchMax);
            source.spatialBlend = spatial ? 1f : 0f;
            source.minDistance = minDistance;
            source.maxDistance = maxDistance;
            source.rolloffMode = rolloff;
            return true;
        }

        /// <summary>Random clip, skipping the one played last time (when there's more than one).</summary>
        private AudioClip PickClip()
        {
            if (clips.Length == 1) return clips[0];

            // First time: any clip. After that: n-1 choices, shifted past the last one.
            int i = _last < 0 ? Random.Range(0, clips.Length) : Random.Range(0, clips.Length - 1);
            if (_last >= 0 && i >= _last) i++;
            _last = i;
            return clips[i];
        }
    }
}
