using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using PFE.Data.Definitions;
using PFE.Systems.Audio;
using PFE.Systems.Map.Actions;
using PFE.Systems.Map.Scripting;
using UnityEngine;

namespace PFE.Systems.Map.Rendering
{
    /// <summary>
    /// Spawns lightweight sprite presenters for room objects that have imported visuals.
    /// Keeps static props and physical props in separate sorting layers while staying
    /// decoupled from gameplay logic.
    /// </summary>
    public sealed class RoomObjectVisualManager
    {
        /// <summary>
        /// The purple/magic highlight AS3 applies to a telekinetically held object's view
        /// (<c>teleTransform</c>/<c>teleFilter</c>, <c>UnitPlayer.as:1815-1819</c>) plus the
        /// front-of-order raise (<c>setChildIndex(..., numChildren - 1)</c>). Shared with
        /// <see cref="PFE.Systems.Inventory.WorldItemPickup"/> for floor loot.
        /// </summary>
        public static readonly Color TelekineticHeldTint = new Color(0.75f, 0.55f, 1f, 1f);
        public const int TelekineticHeldSortingOrderBoost = 500;

        const string DefinitionResourcesRoot = "MapObjects/Definitions";
        const string VisualResourcesRoot = "MapObjects/Visuals";

        readonly RoomInstance _room;
        readonly Transform _staticParent;
        readonly Transform _physicalParent;
        readonly Dictionary<ObjectInstance, Presenter> _presenters = new Dictionary<ObjectInstance, Presenter>();
        readonly Dictionary<string, MapObjectDefinition> _definitionCache = new Dictionary<string, MapObjectDefinition>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, MapObjectVisualDefinition> _visualCache = new Dictionary<string, MapObjectVisualDefinition>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> _missingDefinitions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> _missingVisuals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<ObjectInstance> _seenObjects = new HashSet<ObjectInstance>();
        // A SET, not a List: the sync loop removes each live object from the candidate-stale set as it
        // walks the room. With a List that is `List<T>.Remove` — an O(n) scan plus a shift — inside a
        // loop over n objects, i.e. quadratic every frame. Order is irrelevant here: every entry is
        // unregistered and destroyed independently.
        readonly HashSet<ObjectInstance> _staleObjects = new HashSet<ObjectInstance>();

        // Phase 3.2 (F-05): room MEMBERSHIP is the live-entity boundary for objects, not whether a
        // presenter could be built. `RoomPopulator.CreateHiddenObject` creates boxes with an empty
        // entityId and no authored visual; they still need a stable id. Tracking the set separately
        // from `_presenters` keeps the registry symmetric with the spawn/despawn diff below and lets
        // `TryRegister` stay a cheap no-op on the per-frame SyncPresenters pass.
        readonly HashSet<ObjectInstance> _registeredObjects = new HashSet<ObjectInstance>();

        public AreaTriggerSystem TriggerSystem { get; set; }

        ObjectActionDispatcher _objectActions;

        /// <summary>
        /// The <c>allact</c> dispatcher, used for one question: <b>does this object carry a script we can
        /// actually run?</b> — the admission test for <see cref="DoorPropPresenter"/>.
        ///
        /// <para>Built lazily from <see cref="DoorPropPresenter.CreateSceneDispatcher"/> so there is a
        /// single composition site, and settable so a test can supply a double. Both of its dependencies
        /// are read at call time, which means this must not be touched before
        /// <c>CampaignManager.Initialize</c> has run or <c>map</c> will not be among the registered ids
        /// and the camp's wall map will get no interaction surface for the room's lifetime.</para>
        /// </summary>
        public ObjectActionDispatcher ObjectActions
        {
            get
            {
                if (_objectActions == null)
                {
                    _objectActions = DoorPropPresenter.CreateSceneDispatcher();
                }

                return _objectActions;
            }
            set => _objectActions = value;
        }

        /// <summary>
        /// Whether <paramref name="obj"/> should get a <see cref="DoorPropPresenter"/> — i.e. whether it
        /// is interactable at all.
        ///
        /// <para><b>Extracted as a pure function because this rule has now been wrong twice.</b> It first
        /// admitted only objectType <c>"door"</c>, family Door, or a visual id starting with <c>"door"</c>
        /// — which excluded the seven <c>allact='comein'</c> Z doors on all three counts, so pressing E on
        /// the camp's backroom door did nothing. Family Transition was added for them. Then the camp's wall
        /// map (<c>wmap</c>, <c>allact='map'</c>, <c>tip='box'</c>, family Furniture, visual
        /// <c>viswmap</c>) missed all three of the same tests, so the camp could not send the player
        /// anywhere — the same failure with the same cause. Both times nothing went red, because the
        /// question is a shape question and the answer was a list of shapes.</para>
        ///
        /// <para>Taking the shape values rather than an <see cref="ObjectInstance"/> is what makes it
        /// testable offline: an <c>ObjectInstance</c> needs a <c>MapObjectDefinition</c> to carry a
        /// definition-level <c>allact</c>, and that is a <c>ScriptableObject</c> (an ECall in the offline
        /// harness), while every input here is a string or a bool.</para>
        /// </summary>
        /// <param name="objectType">The placement's <c>type</c>, e.g. <c>"box"</c> or <c>"door"</c>.</param>
        /// <param name="definitionIsInteractiveFamily">
        /// Whether the definition's family is one of the families that own their interaction surface
        /// rather than carrying a script: <c>Door</c>, <c>Transition</c> and <c>Checkpoint</c>.
        ///
        /// <para><b>Checkpoint was added third, for the same reason the first two were.</b> AS3 does not
        /// give a checkpoint an <c>allact</c> — <c>CheckPoint</c> constructs its own <c>Interact</c> with
        /// <c>actFun = activate</c> and <c>userAction = "activate"</c> (<c>CheckPoint.as:86-90</c>), and
        /// <c>Location.as:2008</c> picks the class by <c>tip</c>. The port's <c>DoorPropPresenter</c> is
        /// "the port of AS3's Box interaction surface — and, today, the only IInteractable", so a
        /// checkpoint that is not admitted here cannot be interacted with <i>at all</i>: it falls to
        /// <c>ObjectColliderDebugPresenter</c>, which implements nothing. That was the checkpoint's exact
        /// state — placed, drawn, and inert.</para>
        /// </param>
        /// <param name="visualObjectId">The visual's <c>objectId</c>, or null.</param>
        /// <param name="allAct">The resolved <c>allact</c>, or null/empty when there is none.</param>
        /// <param name="dispatcherHandles">
        /// Asked only when every shape test has failed, and only for a non-empty <paramref name="allAct"/>.
        /// Passing a delegate rather than a dispatcher keeps the caller's dispatcher lazy — it is built
        /// on first use, not once per object.
        /// </param>
        /// <param name="hasInteractScript">
        /// Whether the placement carries its own inline <c>&lt;scr&gt;</c> (see
        /// <see cref="HasInteractScript"/>). This is AS3's third gate, and it is the only one a button
        /// satisfies — see the remark inside.
        /// </param>
        public static bool UsesDoorPresenter(
            string objectType,
            bool definitionIsInteractiveFamily,
            string visualObjectId,
            string allAct,
            Func<string, bool> dispatcherHandles,
            bool hasInteractScript = false,
            bool hasBulletDamageProxy = false)
        {
            if (string.Equals(objectType, "door", StringComparison.OrdinalIgnoreCase)) return true;
            if (definitionIsInteractiveFamily) return true;

            if (!string.IsNullOrEmpty(visualObjectId) &&
                visualObjectId.StartsWith("door", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // AS3 builds an `Interact` for an object on ANY of four facts (Box.as:310):
            //
            //     node.@inter.length() || xml.@inter.length() || xml.scr.length() || xml.@scr.length()
            //
            // i.e. the definition authors `inter`, or the placement does, or the placement carries
            // `<scr>` children, or it carries a `scr=` attribute. The clauses above cover the shapes;
            // this one covers the fourth fact, which no shape test can see.
            //
            // It is the ONLY clause a button can satisfy. `knop1` is `tip='box' inter='4' knop='1'`
            // (AllData.as:4907) and the authored placements give it children, not an attribute:
            // `<obj id="knop1" ...><scr act="on" targ="nioLift1"/></obj>` (RoomsSerial.as:129). With no
            // `allact` the dispatcher clause below answers false, so every button in every authored
            // room fell to ObjectColliderDebugPresenter — drawn, with no collider and no IInteractable,
            // i.e. physically unreachable. That is the reported "buttons do nothing".
            if (hasInteractScript) return true;

            // AS3 `Box.as:410` — a definition carrying `actdam` binds a `VirtualUnit` to the box and
            // `Location.as:2007-2009` pushes it into `loc.units`, so the object is a bullet target
            // whether or not it is interactive at all. `knop2` is the only such row, and 27 of its 41
            // placements author neither an `allact` nor a `<scr>` (all six in `buttons4`, the seven in
            // `buttons3`, and the bare ones in `buttons1`/`buttons5..7`) — so every clause above answers
            // false and the button fell to `ObjectColliderDebugPresenter`: drawn, with no collider and
            // no hit surface. That is why shooting one did nothing even though the data and the verb
            // were both present.
            if (hasBulletDamageProxy) return true;

            // The last clause is "this object carries a script the dispatcher can actually run", which no
            // shape test can answer. Deliberately not "has an allact": an unported id would then get a
            // presenter, Dispatch would report it unhandled, and Interact would fall through to
            // ToggleOpen() — so pressing E on a `hack_robot` terminal or a `stand` would start toggling it
            // open. That is a behaviour change for every unported branch, and this pass is not that.
            //
            // No clause is needed for `prob`, even though AS3's gate is `allact || prob != null`
            // (Interact.as:1315). Every object that carries a prob is already admitted above: the prob
            // carriers are exactly four ids — `exit`, `doorout`, `doorprob`, `doorboss` — and all four are
            // in MapObjectDefinition.TransitionIds, so the family clause catches them. A `prob` clause here
            // would be unreachable code that reads like a safeguard, and the next person to move a prob id
            // out of that set would trust it.
            return !string.IsNullOrEmpty(allAct) && dispatcherHandles != null && dispatcherHandles(allAct);
        }

        /// <summary>
        /// Whether a prop's <b>definition</b> authors <c>actdam</c> — AS3's "this box is pressed by
        /// bullets" (<c>Box.as:410</c>, <c>node.@actdam.length()</c>).
        ///
        /// <para><b>Definition, not placement.</b> The attribute is on the <c>AllData</c> row
        /// (<c>knop2</c> is the only one, <c>actdam='1'</c>); a placement-level <c>actdam</c> does
        /// nothing in AS3, and none of the 41 shipped placements authors one.</para>
        ///
        /// <para>Kept as a named test rather than inlined at the call site because the same question is
        /// asked by <c>DoorPropPresenter</c> when it decides whether a solid collider exists — the two
        /// must answer identically or a button is admitted to a presenter that never builds a surface
        /// for it.</para>
        /// </summary>
        public static bool HasBulletDamageProxy(ObjectInstance obj)
        {
            return obj != null &&
                   obj.definition != null &&
                   ShootButtonRules.HasBulletDamageProxy(
                       obj.definition.GetAttribute("actdam", string.Empty));
        }

        /// <summary>
        /// Whether this object carries an inline <b>interact</b> script — the port's reading of AS3
        /// <c>Box.as:320-325</c>, where an <c>xml.scr</c> child with no <c>eve</c> attribute becomes
        /// <c>inter.scrAct</c>.
        ///
        /// <para><b>Only the default event counts.</b> A child with <c>eve="open"</c>, <c>"close"</c>,
        /// <c>"touch"</c> or <c>"die"</c> is a different latch in AS3 (<c>scrOpen</c>/<c>scrClose</c>/
        /// <c>scrTouch</c>/<c>scrDie</c>) and must not make an object clickable on its own — a crate with
        /// only a death script is not a button. <see cref="ObjectInstance.scripts"/> stores the event in
        /// <c>eventName</c>, blank for the default.</para>
        ///
        /// <para><b>The second form is a reference, not an action list.</b> AS3 also accepts
        /// <c>xml.@scr</c> — <c>&lt;obj id="term" scr="stableStory"/&gt;</c> — and resolves it through
        /// <c>Game.getScript</c> into the same <c>inter.scrAct</c> (<c>Box.as:341-343</c>). That is a
        /// <i>different</i> node from the <c>&lt;scr&gt;</c> children, so it survives the importer as a
        /// placement attribute with <see cref="ObjectInstance.scripts"/> still empty. Reading only the
        /// list made every such object invisible to this test, and this test is what admits an object to
        /// the one <c>IInteractable</c> in the project — so a terminal that authors nothing but
        /// <c>scr=</c> was drawn, placed, and permanently unpressable. Four placements in the shipped
        /// data are exactly that shape: the garages sprite-bot wreck, the raiders stable terminal, and
        /// two more <c>term</c> consoles (<c>workshop/room_2_2</c>, <c>art/room_9_1</c>).</para>
        /// </summary>
        public static bool HasInteractScript(ObjectInstance obj)
        {
            if (obj == null) return false;

            // `Box.as:310` admits an object on `xml.@scr.length()` alone, and `:341` then makes that
            // the click script — so the reference counts even with no `<scr>` child at all.
            //
            // **Box placements only.** `Location.as:1999-2001` builds a `Box` for
            // `tip == "box" || tip == "door"` and a `Unit` for everything else, and `Unit.as:1580-1582`
            // reads the same attribute as `scrDie` — a *death* script, not a click script. Six shipped
            // placements are that shape (`megaboss`/`megaboss2` in `thunder`, `zebra` in `hql`, a
            // ranger in `mbase/конец.зад`, two in `comm/room_2_0`); without this gate they would have
            // been handed a `DoorPropPresenter` and pressing E on the thunderhead would have fired its
            // death script.
            if (obj.IsBoxPlacement &&
                !string.IsNullOrEmpty(obj.GetAttribute("scr", string.Empty)))
            {
                return true;
            }

            if (obj.scripts == null) return false;

            for (int i = 0; i < obj.scripts.Count; i++)
            {
                MapObjectScriptData script = obj.scripts[i];
                if (script?.actions == null || script.actions.Count == 0) continue;

                if (string.IsNullOrEmpty(script.eventName) ||
                    string.Equals(script.eventName, "interact", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Whether a prop is a <b>container</b> and so owns a
        /// <see cref="ContainerPropPresenter"/> — the answer to AS3's one and only container switch,
        /// <c>cont != null</c> (<c>Interact.as:1285-1288</c>).
        ///
        /// <para><b>The resolved <c>cont</c> is the whole test.</b> Family, <c>tip</c> and id are
        /// indices; <see cref="ContainerRule.IsContainer"/> is the rule. This deliberately does not
        /// consult <c>MapObjectDefinitionClassifier.ContainerIds</c>, which lists <c>mcrate1</c>…
        /// <c>mcrate5</c> and <c>box</c> — none of which carry <c>cont</c> in the oracle, so they are
        /// pushable crates, not containers.</para>
        ///
        /// <para>Callers must resolve the value with <see cref="ContainerRule.ResolveCont"/> first
        /// (placement over definition), so this takes the resolved string rather than the object.</para>
        /// </summary>
        public static bool UsesContainerPresenter(string resolvedCont)
            => ContainerRule.IsContainer(resolvedCont);

        sealed class Presenter
        {
            public readonly GameObject gameObject;
            public readonly Transform transform;
            public readonly SpriteRenderer renderer;

            public MapObjectVisualDefinition visual;
            public bool usesPhysicalLayer;
            public int frameIndex;

            // Cached at the end of ApplyPresenterVisual, which is the ONLY place these components are
            // added. UpdatePresenter used to call GetComponent<> five times per object per frame to
            // reach them; at 338 props that was ~1,700 native calls every frame for a result that
            // cannot change between applies.
            public AreaTriggerPresenter area;
            public DoorPropPresenter door;
            public ObjectColliderDebugPresenter collider;

            public Presenter(GameObject presenterObject, SpriteRenderer spriteRenderer)
            {
                gameObject = presenterObject;
                transform = presenterObject.transform;
                renderer = spriteRenderer;
            }
        }

        /// <summary>
        /// The service presenters play their open/die samples and ejected loot's landings through —
        /// thread E, replacing the retired <c>SoundBus.Current</c>. Optional so the offline fixtures
        /// that build a manager over a bare room keep compiling; production passes the scene's service.
        /// </summary>
        private readonly ISoundService _soundService;

        public RoomObjectVisualManager(RoomInstance room, Transform staticParent, Transform physicalParent, AreaTriggerSystem triggerSystem = null, ISoundService soundService = null)
        {
            _room = room;
            _staticParent = staticParent;
            _physicalParent = physicalParent != null ? physicalParent : staticParent;
            TriggerSystem = triggerSystem;
            _soundService = soundService;
        }

        public void RefreshAll()
        {
            SyncPresenters(forceRefresh: true);
            UpdatePresenters(0f);
        }

        public void UpdateVisuals(float deltaTime)
        {
            SyncPresenters(forceRefresh: false);
            UpdatePresenters(deltaTime);
        }

        public void DestroyAll()
        {
            foreach (KeyValuePair<ObjectInstance, Presenter> pair in _presenters)
            {
                DestroyPresenter(pair.Value);
            }

            // Unregister by membership set, not by `_presenters`: objects with no visual were still
            // registered and would otherwise stay in the registry after the room is torn down.
            foreach (ObjectInstance registered in _registeredObjects)
            {
                PFE.Core.RuntimeEntityIdContext.Unregister(registered);
            }

            _presenters.Clear();
            _registeredObjects.Clear();
            _seenObjects.Clear();
            _staleObjects.Clear();
        }

        void SyncPresenters(bool forceRefresh)
        {
            if (_room?.objects == null)
            {
                DestroyAll();
                return;
            }

            _seenObjects.Clear();
            _staleObjects.Clear();

            foreach (KeyValuePair<ObjectInstance, Presenter> pair in _presenters)
            {
                _staleObjects.Add(pair.Key);
            }

            for (int i = 0; i < _room.objects.Count; i++)
            {
                ObjectInstance obj = _room.objects[i];
                if (obj == null || !_seenObjects.Add(obj))
                {
                    continue;
                }

                _staleObjects.Remove(obj);

                // Register even when no visual can be resolved: an invisible box is still a live
                // entity with state. An empty `entityId` is derived into a host runtime id here.
                if (_registeredObjects.Add(obj))
                {
                    PFE.Core.RuntimeEntityIdContext.TryRegister(obj, obj.entityId);
                }

                if (!TryResolveRenderableVisual(obj, out MapObjectVisualDefinition visual))
                {
                    RemovePresenter(obj);
                    continue;
                }

                bool shouldUsePhysicalLayer = obj.IsDynamicPhysicalProp();
                if (!_presenters.TryGetValue(obj, out Presenter presenter))
                {
                    presenter = CreatePresenter(obj, visual, shouldUsePhysicalLayer);
                    _presenters.Add(obj, presenter);
                    continue;
                }

                if (forceRefresh ||
                    presenter.visual != visual ||
                    presenter.usesPhysicalLayer != shouldUsePhysicalLayer)
                {
                    ApplyPresenterVisual(presenter, obj, visual, shouldUsePhysicalLayer, resetAnimation: true);
                }
            }

            foreach (ObjectInstance stale in _staleObjects)
            {
                if (_registeredObjects.Remove(stale))
                {
                    PFE.Core.RuntimeEntityIdContext.Unregister(stale);
                }

                RemovePresenter(stale);
            }        }

        void UpdatePresenters(float deltaTime)
        {
            foreach (KeyValuePair<ObjectInstance, Presenter> pair in _presenters)
            {
                UpdatePresenter(pair.Key, pair.Value, deltaTime);
            }
        }

        Presenter CreatePresenter(ObjectInstance obj, MapObjectVisualDefinition visual, bool usesPhysicalLayer)
        {
            string objectLabel = !string.IsNullOrWhiteSpace(obj.code) ? obj.code : obj.objectId;
            GameObject presenterObject = new GameObject($"Object_{objectLabel}");
            Transform parent = usesPhysicalLayer ? _physicalParent : _staticParent;
            presenterObject.transform.SetParent(parent, false);

            SpriteRenderer renderer = presenterObject.AddComponent<SpriteRenderer>();
            renderer.color = Color.white;
            Material presenterMaterial = GetPresenterMaterial();
            if (presenterMaterial != null)
            {
                renderer.sharedMaterial = presenterMaterial;
            }

            Presenter presenter = new Presenter(presenterObject, renderer);
            ApplyPresenterVisual(presenter, obj, visual, usesPhysicalLayer, resetAnimation: true);
            return presenter;
        }

        void ApplyPresenterVisual(
            Presenter presenter,
            ObjectInstance obj,
            MapObjectVisualDefinition visual,
            bool usesPhysicalLayer,
            bool resetAnimation)
        {
            if (presenter == null)
            {
                return;
            }

            presenter.visual = visual;
            presenter.usesPhysicalLayer = usesPhysicalLayer;

            if (resetAnimation)
            {
                presenter.frameIndex = ResolveFrameIndex(obj, visual);
            }

            Transform targetParent = usesPhysicalLayer ? _physicalParent : _staticParent;
            if (presenter.transform.parent != targetParent)
            {
                presenter.transform.SetParent(targetParent, false);
            }

            presenter.renderer.sortingLayerName = usesPhysicalLayer
                ? MapSortingLayers.BackgroundPhysicalObjects
                : MapSortingLayers.BackgroundObject;

            presenter.frameIndex = ResolveFrameIndex(obj, visual);
            Sprite sprite = ResolveFrame(visual, presenter.frameIndex);
            presenter.renderer.sprite = sprite;
            bool heldByTelekinesis = obj != null && obj.IsHeldByTelekinesis();
            presenter.renderer.sortingOrder = ComputeSortingOrder(obj, visual)
                + (heldByTelekinesis ? TelekineticHeldSortingOrderBoost : 0);
            presenter.renderer.color = heldByTelekinesis ? TelekineticHeldTint : Color.white;
            presenter.transform.localPosition = ResolveLocalPosition(obj, visual, sprite);
            presenter.transform.localScale = ResolveLocalScale(obj, visual);
            bool isArea = string.Equals(obj.objectType, "area", StringComparison.OrdinalIgnoreCase) ||
                          (visual != null && string.Equals(visual.visualId, "visArea", StringComparison.OrdinalIgnoreCase));
            presenter.renderer.enabled = !isArea && sprite != null && obj.isActive;

            if (isArea)
            {
                AreaTriggerPresenter triggerPresenter = presenter.gameObject.GetComponent<AreaTriggerPresenter>();
                if (triggerPresenter == null)
                {
                    triggerPresenter = presenter.gameObject.AddComponent<AreaTriggerPresenter>();
                }
                triggerPresenter.Initialize(_room, obj, TriggerSystem);
            }

            // DoorPropPresenter is the port of AS3's Box interaction surface — and, today, the only
            // IInteractable in the project, so anything it does not claim cannot be interacted with at
            // all. AS3 picks the class by `tip` (`Location.as:2008`: `tip == "box" || tip == "door"`
            // -> `new Box(...)`), so a `tip='box'` object with a script is a first-class citizen there.
            //
            // This test used to admit only objectType "door", family Door, or a visual id starting with
            // "door" — which excluded the seven Z doors on all three counts: they import as type "box",
            // the classifier files them under family Transition (`MapObjectDefinition.TransitionIds`),
            // and their visual is `visindoor2`, whose objectId is "indoor2". They therefore fell to
            // ObjectColliderDebugPresenter, which implements nothing, and pressing E on the camp's main
            // backroom door did nothing at all.
            //
            // Family Transition is exactly the set with no other route: eight definitions — `exit` plus
            // `inbasedoor`, `indoor1..4`, `inencldoor`, `instdoor`, all `tip='box'` and all `inter>0`,
            // seven of them the `allact='comein'` Z doors. The presenter then decides for itself whether
            // to stamp tiles and whether to open and close (see DoorPropPresenter.IsDoorBox), so the
            // Z doors get interaction without acquiring a solid closed state they never had in AS3.
            //
            // See UsesDoorPresenter for the full history — this rule has been wrong twice, and the second
            // time was the camp's wall map (`wmap`, `allact='map'`), which is what lets the camp send the
            // player to a land at all. The dispatcher clause is asked last and lazily, so a door never
            // pays for building a dispatcher it does not consult.
            bool usesDoorPresenter = UsesDoorPresenter(
                obj.objectType,
                obj.definition != null &&
                    (obj.definition.family == MapObjectFamily.Door ||
                     obj.definition.family == MapObjectFamily.Transition ||
                     obj.definition.family == MapObjectFamily.Checkpoint),
                visual != null ? visual.objectId : null,
                obj.GetAllAct(),
                allAct => ObjectActions.Handles(allAct),
                // AS3 `Box.as:310`'s `xml.scr.length()` gate — the only one a button satisfies, since a
                // `knop1` placement authors children instead of an `allact`. Asked here rather than in
                // UsesDoorPresenter so the rule stays a pure function of its arguments.
                HasInteractScript(obj),
                // AS3 `Box.as:410`'s `actdam` gate — the bullet-pressed button, which needs neither an
                // `allact` nor a `<scr>` to be a target.
                HasBulletDamageProxy(obj));

            // AS3 checks `cont` BEFORE the door branch — Interact.actOsn() runs `cont != null -> loot()`
            // (Interact.as:1285-1288) and only then falls through to the door/knop toggle (:1294-1314).
            // So a prop that is both is looted, not opened, and the container branch is asked first.
            // In the shipped data the two sets do not overlap (no <obj> row with a door id carries
            // `cont`), so this ordering is faithful without moving any existing door.
            bool usesContainerPresenter = UsesContainerPresenter(ContainerRule.ResolveCont(
                obj.GetAttribute("cont", null),
                obj.definition != null ? obj.definition.containerId : null));

            if (usesContainerPresenter)
            {
                ContainerPropPresenter containerPresenter = presenter.gameObject.GetComponent<ContainerPropPresenter>();
                if (containerPresenter == null)
                {
                    containerPresenter = presenter.gameObject.AddComponent<ContainerPropPresenter>();
                }
                containerPresenter.Initialize(_room, obj, visual, presenter.renderer, _soundService,
                    TriggerSystem, ObjectActions);
            }
            else if (usesDoorPresenter)
            {
                DoorPropPresenter doorPresenter = presenter.gameObject.GetComponent<DoorPropPresenter>();
                if (doorPresenter == null)
                {
                    doorPresenter = presenter.gameObject.AddComponent<DoorPropPresenter>();
                }
                doorPresenter.Initialize(_room, obj, visual, presenter.renderer, TriggerSystem, _soundService);

                // Hand over the dispatcher the admission test above was answered from, so the presenter
                // runs the same one. Without this each presenter would build its own from the same
                // inputs — correct today, but it is a second composition site that can drift.
                doorPresenter.ObjectActions = ObjectActions;
            }

            if (!isArea && !usesDoorPresenter && !usesContainerPresenter)
            {
                ObjectColliderDebugPresenter colPresenter = presenter.gameObject.GetComponent<ObjectColliderDebugPresenter>();
                if (colPresenter == null)
                {
                    colPresenter = presenter.gameObject.AddComponent<ObjectColliderDebugPresenter>();
                }
                colPresenter.Initialize(_room, obj, visual);
            }

            // Cache the three components UpdatePresenter polls. This method is the ONLY place they are
            // ever added (the three AddComponent calls above and the AreaTriggerPresenter one), so
            // refreshing here is sufficient — and it turns five GetComponent calls per object per frame
            // into three per apply.
            presenter.area = presenter.gameObject.GetComponent<AreaTriggerPresenter>();
            presenter.door = presenter.gameObject.GetComponent<DoorPropPresenter>();
            presenter.collider = presenter.gameObject.GetComponent<ObjectColliderDebugPresenter>();
        }

        void UpdatePresenter(ObjectInstance obj, Presenter presenter, float deltaTime)
        {
            if (obj == null || presenter == null || presenter.visual == null)
            {
                return;
            }

            bool isArea = string.Equals(obj.objectType, "area", StringComparison.OrdinalIgnoreCase) ||
                          (presenter.visual != null && string.Equals(presenter.visual.visualId, "visArea", StringComparison.OrdinalIgnoreCase));

            if (!obj.isActive)
            {
                presenter.renderer.enabled = false;
                if (presenter.area != null)
                {
                    presenter.area.UpdateActiveState();
                }
                if (presenter.collider != null)
                {
                    presenter.collider.UpdateDebugVisual();
                }
                return;
            }

            DoorPropPresenter doorPresenter = presenter.door;
            if (doorPresenter == null)
            {
                int nextFrame = ResolveFrameIndex(obj, presenter.visual);
                if (nextFrame != presenter.frameIndex)
                {
                    presenter.frameIndex = nextFrame;
                    presenter.renderer.sprite = ResolveFrame(presenter.visual, presenter.frameIndex);
                }
            }
            else
            {
                // Scripts change a door's state without going through the presenter:
                // `AreaTriggerSystem.DispatchObjectCommand`'s open/close/swap verbs write
                // `runtimeState.isOpen` and re-stamp the tiles, and nothing used to tell the sprite.
                // The visible result was a platform that stayed drawn while its collision had gone —
                // `rooms_begin/room_4_1`'s knop is exactly that case. Cheap to poll: this loop already
                // visits every object, and the sync early-outs on the frame index.
                doorPresenter.SyncVisualToState();
                presenter.frameIndex = doorPresenter.CurrentFrame;
            }

            bool heldByTelekinesis = obj.IsHeldByTelekinesis();
            presenter.renderer.sortingOrder = ComputeSortingOrder(obj, presenter.visual)
                + (heldByTelekinesis ? TelekineticHeldSortingOrderBoost : 0);
            presenter.renderer.color = heldByTelekinesis ? TelekineticHeldTint : Color.white;
            presenter.transform.localPosition = ResolveLocalPosition(obj, presenter.visual, presenter.renderer.sprite);
            presenter.transform.localScale = ResolveLocalScale(obj, presenter.visual);
            presenter.renderer.enabled = !isArea && presenter.renderer.sprite != null;

            if (presenter.area != null)
            {
                presenter.area.UpdateActiveState();
            }
            if (presenter.collider != null)
            {
                presenter.collider.UpdateDebugVisual();
            }
        }

        void RemovePresenter(ObjectInstance obj)
        {
            if (obj == null || !_presenters.TryGetValue(obj, out Presenter presenter))
            {
                return;
            }

            _presenters.Remove(obj);
            DestroyPresenter(presenter);
        }

        static void DestroyPresenter(Presenter presenter)
        {
            if (presenter?.gameObject == null)
            {
                return;
            }

            if (Application.isPlaying)
            {
                UnityEngine.Object.Destroy(presenter.gameObject);
            }
            else
            {
                UnityEngine.Object.DestroyImmediate(presenter.gameObject);
            }
        }

        bool TryResolveRenderableVisual(ObjectInstance obj, out MapObjectVisualDefinition visual)
        {
            visual = null;
            if (obj == null || !obj.isActive)
            {
                return false;
            }

            MapObjectDefinition definition = ResolveDefinition(obj);
            if (definition?.visual != null && definition.visual.HasFrames)
            {
                visual = definition.visual;
                return true;
            }

            string visualId = definition != null
                ? definition.GetResolvedVisualId()
                : obj.GetResolvedDefinitionId();

            if (string.IsNullOrWhiteSpace(visualId))
            {
                return false;
            }

            visual = LoadVisual(visualId);
            if (visual == null || !visual.HasFrames)
            {
                return false;
            }

            if (definition != null && definition.visual == null)
            {
                definition.visual = visual;
            }

            return true;
        }

        MapObjectDefinition ResolveDefinition(ObjectInstance obj)
        {
            if (obj?.definition != null)
            {
                return obj.definition;
            }

            string definitionId = obj?.GetResolvedDefinitionId();
            if (string.IsNullOrWhiteSpace(definitionId) || _missingDefinitions.Contains(definitionId))
            {
                return null;
            }

            if (!_definitionCache.TryGetValue(definitionId, out MapObjectDefinition definition))
            {
                definition = Resources.Load<MapObjectDefinition>($"{DefinitionResourcesRoot}/{SanitizeResourceId(definitionId)}");
                if (definition != null)
                {
                    _definitionCache[definitionId] = definition;
                }
                else
                {
                    _missingDefinitions.Add(definitionId);
                }
            }

            if (definition != null && obj != null)
            {
                obj.definition = definition;
                if (string.IsNullOrWhiteSpace(obj.definitionId))
                {
                    obj.definitionId = definition.objectId;
                }
            }

            return definition;
        }

        MapObjectVisualDefinition LoadVisual(string visualId)
        {
            if (string.IsNullOrWhiteSpace(visualId) || _missingVisuals.Contains(visualId))
            {
                return null;
            }

            if (_visualCache.TryGetValue(visualId, out MapObjectVisualDefinition visual))
            {
                return visual;
            }

            visual = Resources.Load<MapObjectVisualDefinition>($"{VisualResourcesRoot}/{SanitizeResourceId(visualId)}");
            if (visual != null)
            {
                _visualCache[visualId] = visual;
                return visual;
            }

            _missingVisuals.Add(visualId);
            return null;
        }

        static Sprite ResolveFrame(MapObjectVisualDefinition visual, int frameIndex)
        {
            if (visual == null || !visual.HasFrames)
            {
                return null;
            }

            int clampedFrame = Mathf.Clamp(frameIndex, 0, visual.frames.Length - 1);
            return visual.frames[clampedFrame];
        }

        static int ResolveFrameIndex(ObjectInstance obj, MapObjectVisualDefinition visual)
        {
            if (visual == null || !visual.HasFrames)
            {
                return 0;
            }

            int lastFrameIndex = visual.frames.Length - 1;
            if (lastFrameIndex <= 0 || obj?.runtimeState == null)
            {
                return 0;
            }

            if (obj.runtimeState.isDestroyed || obj.runtimeState.isExploded)
            {
                return lastFrameIndex;
            }

            if (obj.runtimeState.lootState > 0)
            {
                return Mathf.Min(lastFrameIndex, visual.frames.Length >= 3 ? 2 : 1);
            }

            if (obj.runtimeState.isOpen)
            {
                // Imported prop sheets are in AS3 movieclip order: 0 = closed, 1 = open,
                // 2 = looted/empty, and (when present) the last frame = destroyed.
                // This branch used to return 2 for any sheet with 3+ frames, which collapsed
                // "open", "looted" and "destroyed" onto the same sprite and made the lootState
                // branch above dead code. Openable props are animated by DoorPropPresenter anyway,
                // so this is the container/box state mapping.
                return visual.frames.Length >= 3 ? 1 : Mathf.Min(lastFrameIndex, 1);
            }

            return 0;
        }

        static int ComputeSortingOrder(ObjectInstance obj, MapObjectVisualDefinition visual)
        {
            int depthOrder = Mathf.FloorToInt(obj.position.y / Mathf.Max(1f, WorldConstants.TILE_SIZE));
            return visual.sortingOrder - depthOrder;
        }

        static Vector3 ResolveLocalPosition(ObjectInstance obj, MapObjectVisualDefinition visual, Sprite sprite)
        {
            Vector2 anchorPixels = obj.position;
            if (visual != null)
            {
                anchorPixels += visual.localOffset;

                // AS3 positions a MovieClip by its REGISTRATION POINT, while the SWF exporter pads each
                // frame to the symbol's full bounds. When the padding is at the BOTTOM (vischeckpoint is
                // 130x229 with 40 transparent pixels below the art), bottom-aligning the frame lifts the
                // drawing off the floor. `artBottomInsetPixels` is measured from the opaque bbox at
                // import time; see CheckpointVisualRules.ArtBottomInsetPixels and the measurement in
                // docs/OnMapObjects/07_PropFootprint_2026-11-01.md. Zero for every other visual.
                anchorPixels.y -= visual.artBottomInsetPixels;
            }

            bool isArea = string.Equals(obj?.objectType, "area", StringComparison.OrdinalIgnoreCase) ||
                          (visual != null && string.Equals(visual.visualId, "visArea", StringComparison.OrdinalIgnoreCase));
            if (isArea)
            {
                // Area triggers are anchored at their bottom-left in room pixel space.
                // Do not apply sprite pivot compensation.
                return WorldCoordinates.PixelToUnity(anchorPixels);
            }

            if (visual == null || sprite == null)
            {
                return WorldCoordinates.PixelToUnity(anchorPixels);
            }

            Vector2 spriteSize = sprite.rect.size;
            Vector2 desiredPivotPixels = new Vector2(
                spriteSize.x * visual.pivot.x,
                spriteSize.y * visual.pivot.y);
            Vector2 pivotCompensation = sprite.pivot - desiredPivotPixels;
            return WorldCoordinates.PixelToUnity(anchorPixels + pivotCompensation);
        }

        static Vector3 ResolveLocalScale(ObjectInstance obj, MapObjectVisualDefinition visual)
        {
            if (obj == null)
            {
                return Vector3.one;
            }

            bool isArea = string.Equals(obj.objectType, "area", StringComparison.OrdinalIgnoreCase) ||
                          (visual != null && string.Equals(visual.visualId, "visArea", StringComparison.OrdinalIgnoreCase));

            if (isArea)
            {
                float w = TryParseFloatAttribute(obj, "w", 2f);
                float h = TryParseFloatAttribute(obj, "h", 2f);
                if (w <= 0f) w = 2f;
                if (h <= 0f) h = 2f;

                float baseWidth = visual != null && visual.pixelSize.x > 0 ? visual.pixelSize.x : 100f;
                float baseHeight = visual != null && visual.pixelSize.y > 0 ? visual.pixelSize.y : 100f;

                float scaleX = (w * WorldConstants.TILE_SIZE) / baseWidth;
                float scaleY = (h * WorldConstants.TILE_SIZE) / baseHeight;
                return new Vector3(scaleX, scaleY, 1f);
            }

            return Vector3.one;
        }

        static float TryParseFloatAttribute(ObjectInstance obj, string key, float defaultValue)
        {
            if (obj == null)
            {
                return defaultValue;
            }

            string raw = obj.GetAttribute(key, string.Empty);
            return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                ? parsed
                : defaultValue;
        }

        /// <summary>
        /// Delegates to <see cref="SpritePresenterMaterial"/> so the prop presenters and the unit
        /// spawner cannot drift onto different shaders.
        /// </summary>
        static Material GetPresenterMaterial()
        {
            return SpritePresenterMaterial.Get();
        }

        static string SanitizeResourceId(string rawId)
        {
            if (string.IsNullOrWhiteSpace(rawId))
            {
                return string.Empty;
            }

            char[] invalidChars = Path.GetInvalidFileNameChars();
            string sanitized = rawId;
            for (int i = 0; i < invalidChars.Length; i++)
            {
                sanitized = sanitized.Replace(invalidChars[i], '_');
            }

            return sanitized;
        }
    }
}
