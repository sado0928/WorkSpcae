using System.Collections.Generic;
using UnityEngine;

namespace Game.Runtime.Hotfix
{
    // 功能全面、通用的声源管理器
    // 职责：
    // 1. BGM/SFX/Voice 分类管理。
    // 2. BGM 切换，预留淡入淡出参数。
    // 3. SFX 对象池管理。
    // 4. 2D/3D 音效支持。
    // 5. 音量持久化与全局开关。
    public class AudioMgr
    {
        #region 字段与属性

        private App m_App;
        private Transform m_AudioRoot;

        // 音源组件
        private AudioSource m_BGMSource;
        private AudioSource m_VoiceSource;
        private List<AudioSource> m_SFXPool;
        // 每个播放中的音源持有一次加载引用，播放结束或被抢占时归还。
        private readonly Dictionary<AudioSource, AudioClip> m_PlayingClips = new();
        private readonly List<AudioSource> m_FinishedSources = new();
        private bool m_Destroyed;
        private int m_MaxSFXCount = 16; // 最大同时播放音效数

        // 设置
        private float m_GlobalVolume = 1.0f;
        private float m_MusicVolume = 1.0f;
        private float m_SoundVolume = 1.0f;
        private float m_VoiceVolume = 1.0f;
        private bool m_IsMute = false;

        // 状态
        private string m_CurrentBGMPath;
        private float m_BGMTargetVolume = 1.0f;
        private float m_FadeSpeed = 1.5f;
        private bool m_IsFading = false;

        // 监听器
        private AudioListener m_MainListener;

        #endregion

        #region 生命周期

        public AudioMgr()
        {
            m_App = Global.gApp;

            // 创建音频根节点
            GameObject go = new GameObject("AudioRoot");
            m_AudioRoot = go.transform;
            m_AudioRoot.SetParent(m_App.m_KeepNode);

            // 1. 先清理场景中可能存在的冗余监听器（比如 LogoScene 自带的）
            AudioListener[] listeners = Object.FindObjectsOfType<AudioListener>();
            foreach (var l in listeners)
            {
                Object.Destroy(l);
                Debug.Log($"[AudioMgr] Removed initial AudioListener on {l.gameObject.name} to ensure framework's listener is unique.");
            }

            // 2. 建立常驻监听器 (属于框架，不随场景销毁)
            m_MainListener = m_AudioRoot.gameObject.AddComponent<AudioListener>();

            // 初始化音源
            m_BGMSource = CreateAudioSource("BGMSource", true);
            m_VoiceSource = CreateAudioSource("VoiceSource", false);
            m_SFXPool = new List<AudioSource>();

            LoadSettings();
        }

        // 每帧驱动：处理监听器同步与冗余清理
        public void OnIUpdate(float dt)
        {
            foreach (var source in m_PlayingClips.Keys)
            {
                if (source == m_BGMSource) continue; // BGM 暂停后仍需恢复
                if (source == null || !source.isPlaying) m_FinishedSources.Add(source);
            }
            foreach (var source in m_FinishedSources) ReleaseClip(source);
            m_FinishedSources.Clear();

            // 监听器位置同步 (关键：支持 3D 音效随相机移动)
            // 即使场景切换，只要新相机标记为 MainCamera，听觉中心就会自动跟过去
            if (Camera.main != null)
            {
                m_AudioRoot.position = Camera.main.transform.position;
                m_AudioRoot.rotation = Camera.main.transform.rotation;
            }

            // 二次保险：防止新场景异步加载后又带进来新的监听器
            if (Time.frameCount % 60 == 0)
            {
                AudioListener[] listeners = Object.FindObjectsOfType<AudioListener>();
                if (listeners.Length > 1)
                {
                    foreach (var l in listeners)
                    {
                        if (l != m_MainListener) Object.Destroy(l);
                    }
                }
            }
        }

        // 停止所有播放并释放音频引用，之后返回的加载结果由 CanPlay 处理。
        public void OnDestroy()
        {
            m_Destroyed = true;
            foreach (var source in new List<AudioSource>(m_PlayingClips.Keys)) ReleaseClip(source);
            if (m_AudioRoot != null)
            {
                Global.gApp.gResMgr.Destroy(m_AudioRoot.gameObject);
            }
        }

        #endregion

        #region 外部接口 - 设置与音量控制

        // 立即更新音乐和语音的静音状态，音效从下一次播放起生效。
        public void SetMute(bool isMute)
        {
            m_IsMute = isMute;
            PlayerPrefs.SetInt(AudioDefine.IsMuteKey, isMute ? 1 : 0);
            ApplyBGMVolume();
            ApplyVoiceVolume();
            // 已播放的音效通常不动态改静音，下次播放生效
        }

        // 音乐音量限制在 0 到 1 之间，并写入本地设置。
        public void SetMusicVolume(float volume)
        {
            m_MusicVolume = Mathf.Clamp01(volume);
            PlayerPrefs.SetFloat(AudioDefine.MusicVolumeKey, m_MusicVolume);
            ApplyBGMVolume();
        }

        // 保存音效音量，后续播放使用新值。
        public void SetSoundVolume(float volume)
        {
            m_SoundVolume = Mathf.Clamp01(volume);
            PlayerPrefs.SetFloat(AudioDefine.SoundVolumeKey, m_SoundVolume);
        }

        #endregion

        #region 外部接口 - 背景音乐

        // 根据配置 Key 播放 BGM
        // 相同路径不会重复加载。fade 参数预留，当前直接切换音乐。
        public void PlayBGM(string key, bool fade = true)
        {
            AudioConfig config = AudioDefine.GetAudioConfig(key);
            if (config == null)
            {
                Debug.LogError($"[AudioMgr] PlayBGM failed, key not found: {key}");
                return;
            }

            if (config.Path == m_CurrentBGMPath) return;

            m_CurrentBGMPath = config.Path;
            bool forceGlobal = config.ResTypeByScene == ResTypeByScene.Global;

            m_App.gResMgr.LoadAudioAsync(config.Path, (clip) =>
            {
                if (!CanPlay(clip))
                {
                    if (m_CurrentBGMPath == config.Path) m_CurrentBGMPath = null;
                    return;
                }

                // 确保异步加载回来后，还是我们要播的那首（防止连续切换导致的错乱）
                if (m_CurrentBGMPath != config.Path)
                {
                    m_App.gResMgr.ReleaseAsset(clip);
                    return;
                }

                BindClip(m_BGMSource, clip);
                m_BGMSource.Play();
                ApplyBGMVolume();
            }, forceGlobal);
        }

        // 停止播放并释放当前音频，尚未完成的旧请求按路径失效。
        public void StopBGM()
        {
            ReleaseClip(m_BGMSource);
            m_CurrentBGMPath = null;
        }

        public void PauseBGM() => m_BGMSource.Pause();

        public void UnPauseBGM() => m_BGMSource.UnPause();

        #endregion

        #region 外部接口 - 音效与语音

        // 根据配置 Key 播放 2D 音效
        public void PlaySFX(string key)
        {
            if (m_IsMute) return;

            AudioConfig config = AudioDefine.GetAudioConfig(key);
            if (config == null)
            {
                Debug.LogError($"[AudioMgr] PlaySFX failed, key not found: {key}");
                return;
            }

            bool forceGlobal = config.ResTypeByScene == ResTypeByScene.Global;

            m_App.gResMgr.LoadAudioAsync(config.Path, (clip) =>
            {
                if (!CanPlay(clip)) return;
                AudioSource source = GetAvailableSFXSource();
                source.transform.position = Vector3.zero;
                source.spatialBlend = 0; // 2D
                BindClip(source, clip);
                source.volume = m_SoundVolume * m_GlobalVolume;
                source.Play();
            }, forceGlobal);
        }

        // 根据配置 Key 在指定位置播放音效 (一次性)
        public void PlaySFXAtPos(string key, Vector3 position)
        {
            if (m_IsMute) return;

            AudioConfig config = AudioDefine.GetAudioConfig(key);
            if (config == null) return;

            bool forceGlobal = config.ResTypeByScene == ResTypeByScene.Global;

            m_App.gResMgr.LoadAudioAsync(config.Path, (clip) =>
            {
                if (!CanPlay(clip)) return;
                AudioSource source = GetAvailableSFXSource();
                source.transform.position = position;
                source.spatialBlend = 1.0f; // 3D
                BindClip(source, clip);
                source.volume = m_SoundVolume * m_GlobalVolume;
                source.minDistance = 1.0f;
                source.maxDistance = 20.0f;
                source.Play();
            }, forceGlobal);
        }

        // 根据配置 Key 挂载到指定物体的 3D 音效
        public void PlaySFXOnTransform(string key, Transform target)
        {
            if (m_IsMute || target == null) return;

            AudioConfig config = AudioDefine.GetAudioConfig(key);
            if (config == null) return;

            bool forceGlobal = config.ResTypeByScene == ResTypeByScene.Global;

            m_App.gResMgr.LoadAudioAsync(config.Path, (clip) =>
            {
                if (!CanPlay(clip)) return;
                if (target == null)
                {
                    m_App.gResMgr.ReleaseAsset(clip);
                    return;
                }

                GameObject go = new GameObject("Temp3DAudio");
                go.transform.SetParent(target);
                go.transform.localPosition = Vector3.zero;

                AudioSource source = go.AddComponent<AudioSource>();
                BindClip(source, clip);
                source.spatialBlend = 1.0f;
                source.volume = m_SoundVolume * m_GlobalVolume;
                source.Play();

                // 使用框架定时器代替原生延迟销毁，确保切场景安全
                Global.gApp.gTimerMgr.AddTimer(clip.length + 0.1f, 1, (t, isEnd) =>
                {
                    if (go != null) Object.Destroy(go);
                });
            }, forceGlobal);
        }

        // 根据配置 Key 播放语音
        public void PlayVoice(string key)
        {
            AudioConfig config = AudioDefine.GetAudioConfig(key);
            if (config == null) return;

            bool forceGlobal = config.ResTypeByScene == ResTypeByScene.Global;

            m_App.gResMgr.LoadAudioAsync(config.Path, (clip) =>
            {
                if (!CanPlay(clip)) return;
                BindClip(m_VoiceSource, clip);
                m_VoiceSource.Play();
                ApplyVoiceVolume();
            }, forceGlobal);
        }

        // 智能播放：自动根据配置类型选择播放方式
        public void Play(string key)
        {
            AudioConfig config = AudioDefine.GetAudioConfig(key);
            if (config == null) return;

            switch (config.Type)
            {
                case AudioType.BGM:
                    PlayBGM(key);
                    break;
                case AudioType.SFX:
                    PlaySFX(key);
                    break;
                case AudioType.Voice:
                    PlayVoice(key);
                    break;
                case AudioType.SFX3D:
                    PlaySFXAtPos(key, Vector3.zero);
                    break;
            }
        }

        #endregion

        #region 内部接口 - 音源与引用

        // 加载返回时若管理器已销毁，直接归还音频引用。
        private bool CanPlay(AudioClip clip)
        {
            if (clip == null) return false;
            if (!m_Destroyed) return true;
            m_App.gResMgr.ReleaseAsset(clip);
            return false;
        }

        // 切换音源前先释放旧片段，避免池中音源重复持有资源。
        private void BindClip(AudioSource source, AudioClip clip)
        {
            ReleaseClip(source);
            source.clip = clip;
            m_PlayingClips.Add(source, clip);
        }

        // 先断开音源与片段的关联，再归还这次加载的引用。
        private void ReleaseClip(AudioSource source)
        {
            if (!m_PlayingClips.TryGetValue(source, out var clip)) return;
            m_PlayingClips.Remove(source);
            if (source != null)
            {
                source.Stop();
                source.clip = null;
            }
            m_App.gResMgr.ReleaseAsset(clip);
        }

        private AudioSource CreateAudioSource(string name, bool loop, Transform parent = null)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent ?? m_AudioRoot);
            AudioSource source = go.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.loop = loop;
            return source;
        }

        // 优先使用闲置音源，达到上限后复用池中的第一个音源。
        private AudioSource GetAvailableSFXSource()
        {
            // 找空闲的
            for (int i = 0; i < m_SFXPool.Count; i++)
            {
                if (!m_SFXPool[i].isPlaying) return m_SFXPool[i];
            }

            // 没找到则创建
            if (m_SFXPool.Count < m_MaxSFXCount)
            {
                AudioSource source = CreateAudioSource($"SFX_{m_SFXPool.Count}", false);
                m_SFXPool.Add(source);
                return source;
            }

            // 还是没找到，抢占最旧的一个或第一个
            return m_SFXPool[0];
        }

        #endregion

        #region 内部接口 - 音量设置

        private void LoadSettings()
        {
            m_MusicVolume = PlayerPrefs.GetFloat(AudioDefine.MusicVolumeKey, AudioDefine.DefaultVolume);
            m_SoundVolume = PlayerPrefs.GetFloat(AudioDefine.SoundVolumeKey, AudioDefine.DefaultVolume);
            m_VoiceVolume = PlayerPrefs.GetFloat(AudioDefine.VoiceVolumeKey, AudioDefine.DefaultVolume);
            m_IsMute = PlayerPrefs.GetInt(AudioDefine.IsMuteKey, 0) == 1;

            ApplyBGMVolume();
            ApplyVoiceVolume();
        }

        private void ApplyBGMVolume()
        {
            if (m_BGMSource != null)
            {
                m_BGMSource.mute = m_IsMute;
                m_BGMSource.volume = m_MusicVolume * m_GlobalVolume;
            }
        }

        private void ApplyVoiceVolume()
        {
            if (m_VoiceSource != null)
            {
                m_VoiceSource.mute = m_IsMute;
                m_VoiceSource.volume = m_VoiceVolume * m_GlobalVolume;
            }
        }

        #endregion
    }
}
