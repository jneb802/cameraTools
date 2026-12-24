using System;
using System.Globalization;
using UnityEngine;

namespace cameraTools.Staging
{
    /// <summary>
    /// A fake player's fight moves (odin#670): attack (press), block, parry and dodge. A fake player has no Character, so
    /// these play the player's own clips through its Animator and act on the creature it answers directly: a swing's
    /// hit frame (the clip's Hit event) deals the weapon's damage to the target, a block reacts on the attacker's hit
    /// frame, a parry staggers the attacker, and a dodge rolls the body along the ground.
    /// </summary>
    internal sealed partial class StagedFigure
    {
        private static readonly int Blocking = Animator.StringToHash("blocking");
        /// <summary>When the clip's hit frame does not come, the hit lands this long after the swing starts.</summary>
        private const float FallbackHit = 1.6f;
        /// <summary>A swing starts once the target is this share of the weapon's reach away.</summary>
        private const float ReachShare = 0.85f;
        private const float CombatTurnRate = 720f;
        private const float RecoverSeconds = 0.45f;
        private const float BlockReactSeconds = 0.4f;
        private const float PushSeconds = 0.2f;
        private const float PushMetres = 0.4f;
        private const float DodgeSeconds = 0.75f;
        private const float DodgeMetres = 3.2f;

        // attack
        private string _target = "";
        private GameObject? _weapon;
        private Attack? _attack;
        private int _swingIndex;
        private int _swingTotal;
        private float _swingGapAfterHit;
        private float _nextSwingAt;
        private bool _hitPending;
        private float _hitDeadline;
        private float _recoverAt = -1f;
        private float? _damage;
        private bool _approaching;
        // block and parry
        private bool _parry;
        private string _blockKey = "";
        private float _blockSince;
        private float _blockDeadline;
        private float _blockEndAt = -1f;
        private Vector3 _pushFrom;
        // dodge
        private Vector3 _dodgeFrom;
        private Vector3 _dodgeDirection;
        private float _dodgeMetres;
        private float _dodgeStart;

        private bool Approaching => Mode == FigureMode.Attack && _approaching;

        /// <summary>The actor a fight move answers: 'against', else a 'toward' that names an actor.</summary>
        private static string Answered(StageAction action) =>
            action.Against.Length > 0 ? action.Against : action.Toward != null && action.Toward.Point == null ? action.Toward.Name : "";

        private Vector3? TargetPosition(string id) => id.Length > 0 ? StageRunner.ActorPosition(id) : null;

        // ---- attack ----

        private void StartAttack(StageAction action)
        {
            if (action.Item.Length > 0) Wear(action.Item);
            _weapon = _right ?? _left ?? throw new InvalidOperationException($"{Id}: attack needs a weapon in hand: give it one in gear or item=<weapon>");
            if (_sheathed)
            {
                _sheathed = false;
                ShowEquipment();
            }
            ItemDrop.ItemData.SharedData shared = Shared(_weapon);
            _attack = action.Secondary ? shared.m_secondaryAttack : shared.m_attack;
            if (_attack == null || _attack.m_attackAnimation.Length == 0) throw new InvalidOperationException($"{_weapon.name} has no {(action.Secondary ? "secondary" : "primary")} attack");
            _target = Answered(action);
            if (_target.Length > 0 && TargetPosition(_target) == null) throw new ArgumentException($"{Id}: no actor '{_target}' to attack");
            _swingIndex = 0;
            _swingTotal = Math.Max(1, action.Count);
            _swingGapAfterHit = action.Json["gap"] != null ? Math.Max(0f, action.Gap) : 0.25f;
            _damage = action.Value;
            _nextSwingAt = Time.time;
            _hitPending = false;
            _recoverAt = -1f;
            _approaching = false;
            // The clips' Hit and trail events reach FigureAnimEvents only while the Animator fires events.
            if (_animator.GetComponent<FigureAnimEvents>() is not FigureAnimEvents events) events = _animator.gameObject.AddComponent<FigureAnimEvents>();
            events.Owner = this;
            _animator.fireEvents = true;
            StageRunner.Instance?.Log(this, $"attacks {(_target.Length > 0 ? _target : "the air")} with {_weapon.name} ({_attack.m_attackAnimation}, {_swingTotal} swings, reach {_attack.m_attackRange:F1} m)");
        }

        private void StepAttack(float dt)
        {
            Vector3? goal = TargetPosition(_target);
            if (goal is Vector3 g) TurnFast(g - Position, dt);
            if (_hitPending)
            {
                _approaching = false;
                if (Time.time > _hitDeadline)
                {
                    StageRunner.Instance?.Log(this, "no hit frame from the clip; the hit lands now");
                    LandHit();
                }
                return;
            }
            if (_swingIndex >= _swingTotal)
            {
                _approaching = false;
                if (Time.time >= _recoverAt)
                {
                    Event("recovered");
                    FinishCombat("attacks done");
                }
                return;
            }
            if (Time.time < _nextSwingAt) return;
            // press: run in until the swing reaches.
            if (goal is Vector3 to && Utils.DistanceXZ(to, Position) > _attack!.m_attackRange * ReachShare)
            {
                _approaching = true;
                _speed = Mathf.MoveTowards(_speed, Pace == WalkSpeed ? RunSpeed : Pace, Acceleration * dt);
                Vector3 offset = to - Position;
                offset.y = 0f;
                Vector3 next = Position + offset.normalized * Mathf.Min(_speed * dt, offset.magnitude);
                next.y = Mathf.Lerp(Position.y, Floor(next, Position.y + StepUp) ?? Position.y, 1f - Mathf.Exp(-20f * dt));
                transform.position = next;
                return;
            }
            _approaching = false;
            int chain = Math.Max(1, _attack!.m_attackChainLevels);
            string clip = _attack.m_attackAnimation + (chain > 1 ? (_swingIndex % chain).ToString(CultureInfo.InvariantCulture) : "");
            _animator.SetTrigger(clip);
            _attack.m_startEffect.Create(transform.position, transform.rotation, transform);
            Replay.ReplayRecorder.Instance?.CaptureTrigger(new ZDOID(User, Key), clip);
            _swingIndex++;
            _hitPending = true;
            _hitDeadline = Time.time + FallbackHit;
            Event("windup", $"{_weapon!.name} {clip}");
        }

        /// <summary>The swing clip's hit frame (its Hit or OnAttackTrigger animation event).</summary>
        internal void ClipHitFrame()
        {
            if (Mode == FigureMode.Attack && _hitPending) LandHit();
        }

        private void LandHit()
        {
            _hitPending = false;
            if (_swingIndex >= _swingTotal) _recoverAt = Time.time + RecoverSeconds;
            else _nextSwingAt = Time.time + _swingGapAfterHit;
            ItemDrop.ItemData.SharedData shared = Shared(_weapon!);
            _attack!.m_triggerEffect.Create(transform.position, transform.rotation, transform);
            Character? victim = _target.Length > 0 ? StageRunner.FindActorCharacter(_target) : null;
            if (victim == null || victim.IsDead())
            {
                Event("hit", "misses");
                return;
            }
            float reach = _attack.m_attackRange + victim.GetRadius() + 0.5f;
            if (Utils.DistanceXZ(victim.transform.position, Position) > reach)
            {
                Event("hit", $"misses {_target} (out of reach)");
                return;
            }
            Vector3 point = victim.GetCenterPoint();
            Vector3 direction = Flat(point - Position) ?? transform.forward;
            HitData.DamageTypes damage = shared.m_damages;
            float total = damage.GetTotalDamage();
            if (_damage is float wanted && total > 0f) damage.Modify(wanted / total);
            else damage.Modify(_attack.m_damageMultiplier);
            HitData hit = new()
            {
                m_damage = damage,
                m_point = point,
                m_dir = direction,
                m_pushForce = shared.m_attackForce,
                m_staggerMultiplier = _attack.m_staggerMultiplier,
                m_toolTier = (short)shared.m_toolTier,
                // No attacker: Character.RPC_Damage drops a hit whose attacker id names no object, and a fake player has none.
                m_skill = shared.m_skillType
            };
            victim.Damage(hit);
            shared.m_hitEffect.Create(point, Quaternion.LookRotation(-direction));
            _attack.m_hitEffect.Create(point, Quaternion.LookRotation(-direction));
            Event("hit", $"{_target} for {damage.GetTotalDamage():F0}");
        }

        // ---- block and parry ----

        private void StartBlock(StageAction action)
        {
            _parry = action.Do == "parry" || action.Json.Value<bool?>("parry") == true;
            _target = Answered(action);
            _blockKey = action.Until.Length > 0 ? action.Until : _target.Length > 0 ? _target + ".hit" : "";
            if (_parry && _target.Length == 0) throw new ArgumentException($"{Id}: parry needs against=<creature>");
            _blockSince = StageRunner.Instance?.SceneTime ?? 0f;
            _blockDeadline = Time.time + (action.Json["hold"] != null ? Math.Max(0.1f, action.Hold) : 4f);
            _blockEndAt = -1f;
            if (_sheathed)
            {
                _sheathed = false;
                ShowEquipment();
            }
            _animator.SetBool(Blocking, true);
        }

        private void StepBlock(float dt)
        {
            if (TargetPosition(_target) is Vector3 goal) TurnFast(goal - Position, dt);
            StageRunner? runner = StageRunner.Instance;
            if (_blockEndAt < 0f && _blockKey.Length > 0 && runner != null && runner.FiredSince(_blockKey, _blockSince))
            {
                ReactToBlockedHit();
                _blockEndAt = Time.time + BlockReactSeconds;
            }
            if (_blockEndAt >= 0f && Time.time < _blockEndAt)
            {
                float pushed = Mathf.Clamp01((Time.time - (_blockEndAt - BlockReactSeconds)) / PushSeconds);
                Vector3 next = _pushFrom - transform.forward * (Mathf.Sin(pushed * Mathf.PI * 0.5f) * (_parry ? PushMetres * 0.5f : PushMetres));
                next.y = Mathf.Lerp(Position.y, Floor(next, Position.y + StepUp) ?? Position.y, 1f - Mathf.Exp(-20f * dt));
                transform.position = next;
            }
            if (_blockEndAt >= 0f && Time.time >= _blockEndAt) FinishCombat(_parry ? "parried" : "blocked");
            else if (_blockEndAt < 0f && Time.time > _blockDeadline) FinishCombat("block done");
        }

        /// <summary>The attacker's hit frame met the raised shield: the block clip and effect, and on a parry the attacker staggers.</summary>
        private void ReactToBlockedHit()
        {
            // Humanoid.BlockAttack: the shield's block effect, and the perfect block effect on a parry. The game has no block
            // clip; the shield arm takes the hit as a short push back along the ground.
            Vector3 at = _vis.m_leftHand != null ? _vis.m_leftHand.position : AimPoint;
            if (_left != null) Shared(_left).m_blockEffect.Create(at, Quaternion.identity);
            if (_parry) StageRunner.FindPrefab(PrefabName).GetComponent<Humanoid>()?.m_perfectBlockEffect.Create(at, Quaternion.identity);
            _pushFrom = Position;
            Character? attacker = _target.Length > 0 ? StageRunner.FindActorCharacter(_target) : null;
            if (attacker == null) return;
            if (_parry && !attacker.IsDead()) attacker.Stagger(Flat(attacker.transform.position - Position) ?? transform.forward);
            StagedActor.Of(attacker)?.Blocked(_parry, Id);
        }

        // ---- dodge ----

        private void StartDodge(StageAction action)
        {
            _target = Answered(action);
            Vector3 forward = Flat(TargetPosition(_target) - Position) ?? transform.forward;
            Vector3 right = Vector3.Cross(Vector3.up, forward);
            _dodgeDirection = action.Side switch { "left" => -right, "right" => right, "forward" => forward, _ => -forward };
            _dodgeMetres = action.Metres ?? DodgeMetres;
            _dodgeFrom = Position;
            _dodgeStart = Time.time;
            // The player rolls the way it faces (Player.UpdateDodge turns it to the dodge direction).
            transform.rotation = Quaternion.LookRotation(_dodgeDirection);
            _look = _dodgeDirection;
            _speed = 0f;
            _animator.SetTrigger("dodge");
            StageRunner.FindPrefab(PrefabName).GetComponent<Player>()?.m_dodgeEffects.Create(transform.position, Quaternion.identity, transform);
        }

        private void StepDodge(float dt)
        {
            float u = Mathf.Clamp01((Time.time - _dodgeStart) / DodgeSeconds);
            // Fast out of the crouch, slowing into the get-up.
            float travelled = Mathf.Sin(u * Mathf.PI * 0.5f) * _dodgeMetres;
            Vector3 next = _dodgeFrom + _dodgeDirection * travelled;
            next.y = Mathf.Lerp(Position.y, Floor(next, Position.y + StepUp) ?? Position.y, 1f - Mathf.Exp(-20f * dt));
            transform.position = next;
            if (u < 1f) return;
            if (TargetPosition(_target) is Vector3 goal) _look = goal - Position;
            FinishCombat("dodged");
        }

        // ---- shared ----

        private void TurnFast(Vector3 direction, float dt)
        {
            if (Flat(direction) is not Vector3 flat) return;
            _look = flat;
            transform.rotation = Quaternion.RotateTowards(transform.rotation, Quaternion.LookRotation(flat), CombatTurnRate * dt);
        }

        private void FinishCombat(string result)
        {
            EndCombat();
            Finish(result);
        }

        /// <summary>Lowers the shield and stops listening to clip events; called when any fight move ends or is cut.</summary>
        private void EndCombat()
        {
            if (_animator == null) return;
            _animator.SetBool(Blocking, false);
            _animator.fireEvents = false;
            _hitPending = false;
            _approaching = false;
        }

        private string CombatStatus() => Mode switch
        {
            FigureMode.Attack => $" target={(_target.Length > 0 ? _target : "none")} swing={_swingIndex}/{_swingTotal}{(_approaching ? " approaching" : "")}",
            FigureMode.Block => $" target={(_target.Length > 0 ? _target : "none")} {(_parry ? "parry" : "block")} until={_blockKey}",
            _ => $" dodge={_dodgeMetres:F1}m"
        };
    }

    /// <summary>
    /// Receives the player clips' animation events on a fake player (CharacterAnimEvent's names): the swing's hit frame
    /// goes to the fake player, the weapon trail turns on and off, and the rest are accepted so Unity reports no missing receiver.
    /// </summary>
    internal sealed class FigureAnimEvents : MonoBehaviour
    {
        public StagedFigure? Owner;

        public void Hit() => Owner?.ClipHitFrame();
        public void OnAttackTrigger() => Owner?.ClipHitFrame();
        public void TrailOn() => Owner?.GetComponent<VisEquipment>()?.SetWeaponTrails(true);
        public void TrailOff() => Owner?.GetComponent<VisEquipment>()?.SetWeaponTrails(false);
        public void Speed(float speedScale) { }
        public void Chain() { }
        public void ResetChain() { }
        public void FootStep(AnimationEvent e) { }
        public void Jump() { }
        public void Land() { }
        public void TakeOff() { }
        public void Stop(AnimationEvent e) { }
        public void DodgeMortal() { }
        public void GPower() { }
        public void Die() { }
    }
}
