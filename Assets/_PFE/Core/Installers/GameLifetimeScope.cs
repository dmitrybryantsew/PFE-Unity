using System;
using VContainer;
using VContainer.Unity;
using MessagePipe;
using PFE.Core;
using PFE.Core.Input;
using PFE.Core.Messages;
using PFE.Core.Time;
using PFE.Systems.Audio;
using PFE.Systems.Combat;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Map.Scripting;
using PFE.Systems.Physics;
using PFE.Systems.Particles;
using PFE.Systems.Particles.Adapters;
using PFE.Systems.Particles.Rendering;
using PFE.Data;
using PFE.Entities.Player;
using PFE.Entities.Units;
using PFE.Systems.Weapons;
using PFE.Core.Rng;
using PFE.Core.Ids;
using PFE.Core.Scripting;
using PFE.Sim.State;
using PFE.Systems.Campaign;
using PFE.Systems.Trade;
using PFE.UI.Common;
using PFE.UI.PipBuck;
using UnityEngine;

public class GameLifetimeScope : LifetimeScope
{
    [SerializeField] internal SoundService      _soundService;
    [SerializeField] internal MusicService      _musicService;
    [SerializeField] internal ImpactSoundTable  _impactSoundTable;
    [SerializeField] internal PfeInputSettings _inputSettings;
    [SerializeField] internal TileFormDatabase _tileFormDatabase;
    [SerializeField] internal MaterialRenderDatabase _materialRenderDb;
    [SerializeField] internal RoomBackgroundLookup _roomBackgroundLookup;
    [SerializeField] internal PfeDebugSettings _debugSettings;
    [SerializeField] internal GameSettings _gameSettings;
        // VContainer builds the container inside Awake, and Configure() below runs five
        // FindFirstObjectByType scene scans plus the Resources fallbacks. Run 17 showed the
        // BeforeSceneLoad -> AfterSceneLoad window at 1018.6 ms with no region covering any of it,
        // so we could not tell engine scene-load cost from our own container-build cost.
        // LifetimeScope.Awake is protected virtual (verified in VContainer.dll), so this is safe.
        protected override void Awake()
        {
            using (PFE.Core.Profiling.PfeProfiler.Region("boot.lifetimeScope",
                "boot: VContainer container build + Configure's 5 FindFirstObjectByType scene scans + Resources fallbacks"))
            {
                base.Awake();
            }
        }

        protected override void Configure(IContainerBuilder builder)
        {
        // Six contiguous slices of what used to be one 1,000-line body, called in the order the
        // registrations were written in. That order is the boot order: `WithParameter` lambdas resolve
        // eagerly, so a registration moved behind one of them stops being visible to it.
        MessageBrokersInstaller.Install(builder, this);
        SimulationInstaller.Install(builder, this);
        UiAndHudInstaller.Install(builder, this);
        CampaignAndScriptingInstaller.Install(builder, this);
        EngineWiringInstaller.Install(builder, this);
        WorldAndPresentationInstaller.Install(builder, this);
    }

    /// <summary>
    /// Every content id of <paramref name="type"/> in BOTH registry vocabularies — the qualified
    /// store key first, then the bare oracle form. See the <c>SimLootHashContext.SetSources</c> call
    /// in <see cref="GameLifetimeScope.Configure"/> for why both are needed: the wire hash is
    /// computed from whichever form the producing path carried, and the receiver must answer both.
    /// </summary>
    internal static System.Collections.Generic.IEnumerable<string> IdsInBothForms(
        ContentRegistry contentRegistry, PFE.ModAPI.ContentType type)
    {
        foreach (string id in contentRegistry.GetAllIds(type)) yield return id;
        foreach (string bareId in contentRegistry.GetAllBareIds(type)) yield return bareId;
    }

    
}
