using System.Collections.Generic;
using DG.Tweening;
using UnityEngine;
using Zenject;

namespace BaseArchitecture.Core
{
    /// <summary>
    /// Persisted volume/mute state, keyed by an arbitrary channel name.
    /// </summary>
    public class SoundsSaveData : ISaveData
    {
        public const string SaveKey = "SoundsSettings";
        public Dictionary<string, float> ChannelVolumes = new();
        public bool Muted;
    }

    /// <summary>
    /// Generic audio playback system, organized into caller-named "channels" (volume buses).
    /// Looping clips on a channel crossfade between each other automatically.
    /// </summary>
    public interface ISoundsManager : IInitializable
    {
        /// <summary>Plays on a free voice of the channel, cutting the oldest one when all are busy.</summary>
        void PlayOneShot(AudioClip clip, string channel, float volume = 1f, float pitch = 1f);

        void PlayLoop(AudioClip clip, string channel, float volume = 1f, float crossfadeDuration = 0.5f);
        void StopLoop(string channel, float fadeDuration = 0.5f);

        /// <summary>
        /// True if this clip is the active track on some looping channel. One-shots aren't tracked.
        /// </summary>
        bool IsPlaying(AudioClip clip);

        bool IsChannelPlaying(string channel);
        float GetChannelVolume(string channel);
        void SetChannelVolume(string channel, float volume);

        /// <summary>Transient multiplier on a channel's output, never persisted. 1 lifts it.</summary>
        void SetChannelDuck(string channel, float multiplier, float fadeDuration = 0.25f);

        bool IsMuted { get; }
        void SetMuted(bool muted);
    }

    /// <summary>
    /// Where the settings are stored is the deriving game's decision, so this owns playback only.
    /// Fades run on unscaled time, so pausing the game never freezes them.
    /// </summary>
    public abstract class SoundsManager : ISoundsManager
    {
        /// <summary>One looping source. Its fade weight scales the volume it was asked to play at.</summary>
        private class LoopVoiceDTO
        {
            public AudioSource Source;
            public float BaseVolume;
            public float Fade;
        }

        /// <summary>Two voices per channel, so an incoming loop can fade in while the previous one
        /// fades out.</summary>
        private class LoopChannelDTO
        {
            public LoopVoiceDTO VoiceA;
            public LoopVoiceDTO VoiceB;
            public LoopVoiceDTO Active;
            public Tween FadeTween;
            public bool IsStopping;
        }

        private class OneShotVoiceDTO
        {
            public AudioSource Source;
            public float BaseVolume;
            public int StartOrder;
        }

        private class DuckDTO
        {
            public float Multiplier = 1f;
            public Tween Tween;
        }

        private const int DefaultOneShotVoiceCount = 6;

        /// <summary>Web playback only accepts positive pitch.</summary>
        private const float MinPitch = 0.1f;

        public bool IsMuted => _data.Muted;

        /// <summary>One-shot voices each channel owns. When all are busy, the oldest is cut.</summary>
        protected virtual int OneShotVoiceCount => DefaultOneShotVoiceCount;

        private SoundsSaveData _data;
        private GameObject _root;
        private int _oneShotStartOrder;
        private readonly Dictionary<string, List<OneShotVoiceDTO>> _oneShotVoices = new();
        private readonly Dictionary<string, LoopChannelDTO> _loopChannels = new();
        private readonly Dictionary<string, DuckDTO> _ducks = new();

        /// <summary>Load the settings, then hand them to InitializeWithSettings.</summary>
        public abstract void Initialize();

        public void PlayOneShot(AudioClip clip, string channel, float volume = 1f, float pitch = 1f)
        {
            if (clip == null)
            {
                return;
            }

            OneShotVoiceDTO voice = GetFreeOneShotVoice(channel);
            voice.BaseVolume = volume;
            voice.StartOrder = ++_oneShotStartOrder;

            voice.Source.Stop();
            voice.Source.clip = clip;
            voice.Source.pitch = Mathf.Max(pitch, MinPitch);
            voice.Source.volume = GetOutputVolume(channel, volume);
            voice.Source.Play();
        }

        public void PlayLoop(AudioClip clip, string channel, float volume = 1f, float crossfadeDuration = 0.5f)
        {
            if (clip == null)
            {
                return;
            }

            var loopChannel = GetOrCreateLoopChannel(channel);
            var outgoing = loopChannel.Active;

            if (outgoing.Source.clip == clip && outgoing.Source.isPlaying)
            {
                ResumeActiveLoop(channel, loopChannel, volume, crossfadeDuration);
                return;
            }

            loopChannel.FadeTween?.Kill();
            loopChannel.IsStopping = false;

            var incoming = outgoing == loopChannel.VoiceA ? loopChannel.VoiceB : loopChannel.VoiceA;

            incoming.Source.clip = clip;
            incoming.Source.loop = true;
            incoming.BaseVolume = volume;
            SetVoiceFade(channel, incoming, 0f);
            incoming.Source.Play();

            var sequence = DOTween.Sequence().SetUpdate(true);
            sequence.Join(FadeVoice(channel, incoming, 1f, crossfadeDuration));

            if (outgoing.Source.isPlaying)
            {
                sequence.Join(FadeVoice(channel, outgoing, 0f, crossfadeDuration).OnComplete(outgoing.Source.Stop));
            }

            loopChannel.FadeTween = sequence;
            loopChannel.Active = incoming;
        }

        /// <summary>Both voices fade, so a crossfade cut short leaves nothing behind.</summary>
        public void StopLoop(string channel, float fadeDuration = 0.5f)
        {
            if (!_loopChannels.TryGetValue(channel, out var loopChannel) || !loopChannel.Active.Source.isPlaying)
            {
                return;
            }

            loopChannel.FadeTween?.Kill();
            loopChannel.IsStopping = true;

            var sequence = DOTween.Sequence().SetUpdate(true);
            JoinFadeOut(sequence, channel, loopChannel.VoiceA, fadeDuration);
            JoinFadeOut(sequence, channel, loopChannel.VoiceB, fadeDuration);
            sequence.OnComplete(() => loopChannel.IsStopping = false);

            loopChannel.FadeTween = sequence;
        }

        public bool IsPlaying(AudioClip clip)
        {
            foreach (var loopChannel in _loopChannels.Values)
            {
                if (loopChannel.Active.Source.clip == clip && loopChannel.Active.Source.isPlaying)
                {
                    return true;
                }
            }

            return false;
        }

        public bool IsChannelPlaying(string channel)
        {
            return _loopChannels.TryGetValue(channel, out var loopChannel) && loopChannel.Active.Source.isPlaying;
        }

        public float GetChannelVolume(string channel)
        {
            if (_data.ChannelVolumes.TryGetValue(channel, out float volume))
            {
                return volume;
            }

            return 1f;
        }

        public void SetChannelVolume(string channel, float volume)
        {
            _data.ChannelVolumes[channel] = volume;
            SaveSettings(_data);

            ApplyChannelVolume(channel);
        }

        public void SetChannelDuck(string channel, float multiplier, float fadeDuration = 0.25f)
        {
            DuckDTO duck = GetOrCreateDuck(channel);
            float target = Mathf.Clamp01(multiplier);

            duck.Tween?.Kill();

            if (fadeDuration <= 0f)
            {
                SetDuckMultiplier(channel, duck, target);
                return;
            }

            duck.Tween = DOTween.To(() => duck.Multiplier, value => SetDuckMultiplier(channel, duck, value), target,
                fadeDuration).SetUpdate(true);
        }

        public void SetMuted(bool muted)
        {
            _data.Muted = muted;
            SaveSettings(_data);

            foreach (string channel in _loopChannels.Keys)
            {
                ApplyChannelVolume(channel);
            }

            foreach (string channel in _oneShotVoices.Keys)
            {
                ApplyChannelVolume(channel);
            }
        }

        /// <summary>Adopts the stored settings and builds the audio root. Nothing else here works
        /// until it has run.</summary>
        protected void InitializeWithSettings(SoundsSaveData settings)
        {
            _data = settings;
            _root = new GameObject(nameof(SoundsManager));
            Object.DontDestroyOnLoad(_root);
        }

        /// <summary>Persists the settings after a volume or mute change.</summary>
        protected abstract void SaveSettings(SoundsSaveData settings);

        private OneShotVoiceDTO GetFreeOneShotVoice(string channel)
        {
            List<OneShotVoiceDTO> voices = GetOrCreateOneShotVoices(channel);
            OneShotVoiceDTO oldest = voices[0];

            foreach (OneShotVoiceDTO voice in voices)
            {
                if (!voice.Source.isPlaying)
                {
                    return voice;
                }

                if (voice.StartOrder < oldest.StartOrder)
                {
                    oldest = voice;
                }
            }

            return oldest;
        }

        private List<OneShotVoiceDTO> GetOrCreateOneShotVoices(string channel)
        {
            if (_oneShotVoices.TryGetValue(channel, out var voices))
            {
                return voices;
            }

            int count = Mathf.Max(1, OneShotVoiceCount);
            voices = new List<OneShotVoiceDTO>(count);

            for (int i = 0; i < count; i++)
            {
                voices.Add(new OneShotVoiceDTO { Source = CreateSource($"{channel}_OneShot{i}") });
            }

            _oneShotVoices[channel] = voices;
            return voices;
        }

        /// <summary>The same clip asked for again keeps playing. A stop still fading out is turned back
        /// into a fade in.</summary>
        private void ResumeActiveLoop(string channel, LoopChannelDTO loopChannel, float volume, float fadeDuration)
        {
            loopChannel.Active.BaseVolume = volume;
            ApplyLoopVoiceVolume(channel, loopChannel.Active);

            if (!loopChannel.IsStopping)
            {
                return;
            }

            loopChannel.FadeTween?.Kill();
            loopChannel.IsStopping = false;
            loopChannel.FadeTween = FadeVoice(channel, loopChannel.Active, 1f, fadeDuration);
        }

        private void JoinFadeOut(Sequence sequence, string channel, LoopVoiceDTO voice, float duration)
        {
            if (!voice.Source.isPlaying)
            {
                return;
            }

            sequence.Join(FadeVoice(channel, voice, 0f, duration).OnComplete(voice.Source.Stop));
        }

        private Tween FadeVoice(string channel, LoopVoiceDTO voice, float targetFade, float duration)
        {
            return DOTween.To(() => voice.Fade, value => SetVoiceFade(channel, voice, value), targetFade, duration)
                .SetUpdate(true);
        }

        private void SetVoiceFade(string channel, LoopVoiceDTO voice, float fade)
        {
            voice.Fade = fade;
            ApplyLoopVoiceVolume(channel, voice);
        }

        private void SetDuckMultiplier(string channel, DuckDTO duck, float multiplier)
        {
            duck.Multiplier = multiplier;
            ApplyChannelVolume(channel);
        }

        /// <summary>Recomputes every voice of the channel from the volume it was asked to play at, so
        /// fades in progress land on the new level instead of overwriting it.</summary>
        private void ApplyChannelVolume(string channel)
        {
            if (_loopChannels.TryGetValue(channel, out var loopChannel))
            {
                ApplyLoopVoiceVolume(channel, loopChannel.VoiceA);
                ApplyLoopVoiceVolume(channel, loopChannel.VoiceB);
            }

            if (_oneShotVoices.TryGetValue(channel, out var voices))
            {
                foreach (OneShotVoiceDTO voice in voices)
                {
                    voice.Source.volume = GetOutputVolume(channel, voice.BaseVolume);
                }
            }
        }

        private void ApplyLoopVoiceVolume(string channel, LoopVoiceDTO voice)
        {
            voice.Source.volume = voice.Fade * GetOutputVolume(channel, voice.BaseVolume);
        }

        /// <summary>Combines the requested volume with the channel volume, its duck and the mute state.</summary>
        private float GetOutputVolume(string channel, float baseVolume)
        {
            if (IsMuted)
            {
                return 0f;
            }

            return baseVolume * GetChannelVolume(channel) * GetDuckMultiplier(channel);
        }

        private float GetDuckMultiplier(string channel)
        {
            if (_ducks.TryGetValue(channel, out var duck))
            {
                return duck.Multiplier;
            }

            return 1f;
        }

        private DuckDTO GetOrCreateDuck(string channel)
        {
            if (_ducks.TryGetValue(channel, out var duck))
            {
                return duck;
            }

            duck = new DuckDTO();
            _ducks[channel] = duck;
            return duck;
        }

        private LoopChannelDTO GetOrCreateLoopChannel(string channel)
        {
            if (_loopChannels.TryGetValue(channel, out var loopChannel))
            {
                return loopChannel;
            }

            var voiceA = new LoopVoiceDTO { Source = CreateSource($"{channel}_LoopA") };
            var voiceB = new LoopVoiceDTO { Source = CreateSource($"{channel}_LoopB") };

            loopChannel = new LoopChannelDTO { VoiceA = voiceA, VoiceB = voiceB, Active = voiceA };
            _loopChannels[channel] = loopChannel;
            return loopChannel;
        }

        private AudioSource CreateSource(string name)
        {
            var go = new GameObject(name);
            go.transform.SetParent(_root.transform);

            var source = go.AddComponent<AudioSource>();
            source.playOnAwake = false;
            return source;
        }
    }
}
