using System;
using PFE.Systems.Combat;

namespace PFE.Systems.Weapons
{
    public sealed class EnemyWeaponStatSource : IWeaponStatSource
    {
        private readonly Func<float> _mazil;
        private readonly Func<float> _precMultCont;
        private readonly Func<float> _weaponSkillMultiplier;

        public EnemyWeaponStatSource(
            Func<float> mazil = null,
            Func<float> precMultCont = null,
            Func<float> weaponSkillMultiplier = null)
        {
            _mazil = mazil;
            _precMultCont = precMultCont;
            _weaponSkillMultiplier = weaponSkillMultiplier;
        }

        public float ReloadMult => 1f;
        public float RecoilMult => 1f;
        public float JammedMult => 1f;
        public float Recyc => 0f;
        public bool AlicornForm => false;
        public float MeleeDamMult => 1f;
        public float MeleeSpdMult => 1f;
        public float PunchDamMult => 1f;
        public float KickDestroy => 0f;
        public float MeleeRun => MeleeSpringMath.MeleeRunDefaultPx;
        public float MeleeR => MeleeSpringMath.MeleeRDefaultPx;
        public float CritInvis => 0f;
        public float Desintegr => 0f;
        public float AllPrecMult => 1f;
        public float RunPenalty => 0.5f;
        public float JumpPenalty => 0.3f;
        public float BackPenalty => 0.4f;
        public float StayBonus => 0.3f;
        public float MazilAdd => _mazil != null ? _mazil() : 0f;
        public float WeaponRotationMultiplier => 1f;
        public float PrecisionMultiplier => 1f;
        public float PrecMultCont => _precMultCont != null ? _precMultCont() : 1f;
        public float WeaponSkillMultiplier(int skillCode) => _weaponSkillMultiplier != null ? _weaponSkillMultiplier() : 1f;
        public int OwnerWeaponSkillLevel(int skillCode) => HitAvoidance.UnknownOwnerSkillLevel;
        public float AllDamMult => 1f;
        public float GunsDamMult => 1f;
        public float SpellsDamMult => 1f;
        public float DamPony => 1f;
        public float DamZombie => 1f;
        public float DamRobot => 1f;
        public float DamInsect => 1f;
        public float DamMonster => 1f;
        public float DamAlicorn => 1f;
        public float CritCh => 0f;
        public float CritDamMult => 2f;
        public float WeaponPerkStat(string family, string stat, float fallback) => fallback;
    }
}
