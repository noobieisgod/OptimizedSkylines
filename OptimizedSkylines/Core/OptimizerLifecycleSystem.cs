using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using OptimizedSkylines.Settings;

namespace OptimizedSkylines.Core
{
    /// <summary>
    /// Central ECS coordinator registered at LateUpdate.
    /// Re-applies module states on every preload/load (defending against CS2's reload resurrection
    /// bug where returning to Main Menu resets SystemBase.Enabled = true) and drives runtime knobs.
    /// </summary>
    public sealed partial class OptimizerLifecycleSystem : GameSystemBase
    {
        private readonly List<IOptimizationModule> m_Modules = new List<IOptimizationModule>();
        private bool m_SettingsDirty = true;

        public GameMode CurrentGameMode { get; private set; } = GameMode.Other;
        public bool IsInGameOrEditor => CurrentGameMode.IsGameOrEditor();

        public void SetModules(IEnumerable<IOptimizationModule> modules)
        {
            m_Modules.Clear();
            if (modules != null)
            {
                m_Modules.AddRange(modules);
            }
            m_SettingsDirty = true;
        }

        public void MarkSettingsDirty()
        {
            m_SettingsDirty = true;
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            CurrentGameMode = mode;

            for (int i = 0; i < m_Modules.Count; i++)
            {
                try
                {
                    m_Modules[i].OnGamePreload(this, purpose, mode);
                }
                catch (Exception ex)
                {
                    Mod.Log.Warn($"[Lifecycle] OnGamePreload failed in {m_Modules[i].Name}: {ex.Message}");
                }
            }

            m_SettingsDirty = true;
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            CurrentGameMode = mode;

            for (int i = 0; i < m_Modules.Count; i++)
            {
                try
                {
                    m_Modules[i].OnGameLoaded(this, purpose, mode);
                }
                catch (Exception ex)
                {
                    Mod.Log.Warn($"[Lifecycle] OnGameLoaded failed in {m_Modules[i].Name}: {ex.Message}");
                }
            }

            m_SettingsDirty = true;
        }

        protected override void OnUpdate()
        {
            OptimizedSkylinesSettings settings = Mod.Settings;
            if (settings == null)
            {
                return;
            }

            if (m_SettingsDirty)
            {
                m_SettingsDirty = false;
                for (int i = 0; i < m_Modules.Count; i++)
                {
                    try
                    {
                        m_Modules[i].OnSettingsApplied(this, settings);
                    }
                    catch (Exception ex)
                    {
                        Mod.Log.Warn($"[Lifecycle] OnSettingsApplied failed in {m_Modules[i].Name}: {ex.Message}");
                    }
                }
            }

            for (int i = 0; i < m_Modules.Count; i++)
            {
                try
                {
                    m_Modules[i].OnLateUpdate(this, settings);
                }
                catch (Exception ex)
                {
                    Mod.Log.Warn($"[Lifecycle] OnLateUpdate failed in {m_Modules[i].Name}: {ex.Message}");
                }
            }
        }
    }
}
