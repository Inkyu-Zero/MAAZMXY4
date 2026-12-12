"""Offline actor parity, exact-table persistence and model integrity."""
from contextlib import ExitStack, redirect_stdout
from hashlib import sha256
import gzip
import io
import pickle
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "agent"))

import adventure_logic as logic
import adventure_policy as policy


class PolicyTests(unittest.TestCase):
    def test_strategy_option_defaults_to_dp_and_selects_the_actor(self):
        data = json.loads((ROOT / "assets/interface.json").read_bytes())
        task = next(t for t in data["task"] if t["entry"] == "生存大冒险_入口")
        option = data["option"]["生存大冒险答题策略"]
        self.assertIn("生存大冒险答题策略", task["option"])
        self.assertEqual(option["default_case"], option["cases"][0]["name"])
        params = [case["pipeline_override"]["生存大冒险_初始化"]["action"]["param"]["custom_action_param"]
                  for case in option["cases"]]
        self.assertEqual(params, [{"strategy": "dp"}, {"strategy": "rl"}])
        with self.assertRaisesRegex(ValueError, "模型"):
            policy.SurvivalPolicy(b"bad weights")

    def test_incompatible_scoring_and_reordered_choices_are_rejected(self):
        model = policy.MODEL.read_bytes()
        rules = logic.load_data()
        rules["_meta"]["source"] = "changed notes"
        policy.verify_model(model, rules)
        rules["_meta"]["stages"][0]["score_success"] += 1
        with self.assertRaisesRegex(ValueError, "题库规则"):
            policy.verify_model(model, rules)
        rules = logic.load_data()
        rules["events"]["危险任务"]["options"].reverse()
        with self.assertRaisesRegex(ValueError, "题库规则"):
            policy.verify_model(model, rules)

    def test_full_episode_matches_training_observations_and_deterministic_actions(self):
        # SurvivalRL baseline best.zip, seed 0, 玉兔. Each digest comes from the
        # training environment's float32 vector, before the original model acted.
        fixture = [
            ("冒险前没好武器", "b03a2e54b498dfb7", 1, 0),
            ("联盟招人", "caece9f6f67805ae", 3, 6),
            ("造梦威廉", "701eaadcd1e2b763", 2, 12),
            ("四头虫", "641be5f372e4d0d5", 2, 18),
            ("登山黑影", "777ddd2674652221", 2, 27),
            ("老者打坐", "806ff59f21c55386", 2, 36),
            ("螺旋地狱", "1821ff4611cc491a", 3, 45),
            ("幻境阁", "baa8245ff37eed3c", 3, 57),
            ("哮天犬", "5010b47218e28983", 2, 69),
            ("火之祖巫", "428b22d1a83b31d3", 0, 81),
        ]
        events, actor = logic.load_events(), policy.load_policy()
        self.assertEqual(actor.steps, 10_000_000)
        self.assertEqual(set(actor.events), set(events))
        self.assertEqual(set(actor.roles), set(logic.CHARACTERS))
        attrs, seen, total = logic.character_attrs("玉兔"), {}, 0
        for turn, (name, digest, expected, starting_score) in enumerate(fixture):
            seen.setdefault(events[name]["stage"], []).append(name)
            args = (name, attrs, turn, "小玉", seen, total)
            vector = actor.observation(*args)
            self.assertEqual(sha256(vector.tobytes()).hexdigest()[:16], digest)
            self.assertEqual(starting_score, total)
            decision = actor.choose(events, *args)
            self.assertEqual(decision.plan, "rl")
            self.assertEqual(decision.index, expected)
            self.assertEqual(logic.question_score(turn, decision.will_succeed), decision.score)
            total += decision.score
            for key, gain in decision.gains.items():
                attrs[key] += gain

    def test_41_events_use_correct_stage_and_clamp_only_non_health(self):
        events, actor = logic.load_events(), policy.load_policy()
        attrs = {attr: int(attr == "健康") for attr in logic.ATTRS}
        for name, data in events.items():
            turn = actor.turns.tolist().index(data["stage"])
            for role in actor.roles:
                row = actor.observation(name, attrs, turn, role, {}, 0)
                for option, features in zip(logic.get_options(data), row[159:].reshape(4, 34)):
                    success = logic.can_succeed(option, attrs)
                    self.assertEqual(success, bool(features[26]), (name, option.index))
                    gains = option.success if success else option.fail
                    expected = [attrs[k] + gains.get(k, 0) for k in actor.attrs]
                    self.assertEqual((features[27:33] * 20).round().tolist(),
                                     [expected[0]] + [max(0, v) for v in expected[1:]])


class ExactCacheTests(unittest.TestCase):
    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        directory = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        self.path = directory / "table.gz"
        self.addCleanup(logic.reset_exact_memo)
        stack.enter_context(redirect_stdout(io.StringIO()))
        stack.enter_context(patch.multiple(logic, _CACHE_GROWTH=2, _exact_character="小沙",
                                           _exact_fp="test", EXACT_ENABLED=True))
        stack.enter_context(patch.object(logic, "_exact_cache_file", return_value=str(self.path)))
        logic.reset_exact_memo()
        self.assertFalse(logic._exact_cache_load())

    def grow(self, n):
        bucket = logic._exact_memo.setdefault(0, {})
        first = max(bucket, default=0) + 1
        for i in range(first, first + n):
            logic._exact_states += 1
            bucket[i] = 10.0

    def test_save_only_complete_growth_and_restore_across_restarts(self):
        self.grow(2)
        self.assertTrue(logic.save_exact_cache())
        logic.reset_exact_memo()
        self.assertTrue(logic._exact_cache_load())
        self.grow(1)
        self.assertFalse(logic.save_exact_cache())
        self.grow(1)
        self.assertTrue(logic.save_exact_cache())
        self.assertFalse(logic.save_exact_cache())
        logic.reset_exact_memo()
        self.assertTrue(logic._exact_cache_load())
        self.assertEqual(logic.exact_stats(), (4, 4))
        logic._trim_exact_memo()
        self.assertEqual(set(logic._exact_memo[0]), {3, 4})
        self.grow(7)
        self.assertFalse(logic.save_exact_cache())
        logic.maybe_reset_exact_memo("小玉")
        self.assertFalse(logic._exact_cache_load())

    def test_legacy_memo_keeps_all_masks_and_upgrades_only_after_settlement(self):
        a = logic._pack((3, 4, 3, 6, -1, 3))
        b = a + 1
        def old(q, attrs, used):
            return ((q << logic._EXACT_QSHIFT | attrs) << logic._EXACT_MSHIFT) | used
        values = {old(8, a, 3): 1.125, old(8, a, 5): 11.25, old(6, a, 3): 1.125, old(6, b, 3): 6.25}
        with gzip.open(self.path, "wb") as fp:
            pickle.dump((logic._exact_cache_key(3), values, len(values)), fp)
        original = self.path.read_bytes()
        for legacy in (True, False):
            logic.reset_exact_memo()
            self.assertTrue(logic._exact_cache_load())
            self.assertEqual(logic.exact_stats(), (4, 4))
            self.assertEqual(logic._exact_memo[(8 << 16) | 5][a], 11.25)
            self.assertEqual(logic._exact_memo[(6 << 16) | 3], {a: 1.125, b: 6.25})
            self.assertIs(logic._exact_memo[(8 << 16) | 3][a], logic._exact_memo[(6 << 16) | 3][a])
            self.assertEqual(self.path.read_bytes() == original, legacy)
            self.assertEqual(logic.save_exact_cache(), legacy)

    def test_legacy_trim_can_undercount_active_recursion_but_not_extra_missing_states(self):
        for recorded, ok in [(7, True), (13, False), (1, False)]:
            values = {n << 16: 2.5 for n in range(12)}
            with gzip.open(self.path, "wb") as fp:
                pickle.dump((logic._exact_cache_key(3), values, recorded), fp)
            logic.reset_exact_memo()
            with patch.object(logic, "_exact_qstage", [1]*10):
                self.assertEqual(logic._exact_cache_load(), ok)
            self.assertEqual(logic.exact_stats(), (12, 12) if ok else (0, 0))

    def test_large_first_question_may_seed_empty_cache_without_replacing_prior_data(self):
        self.grow(8)
        logic._trim_exact_memo()
        self.assertTrue(logic.save_exact_cache())
        saved = self.path.read_bytes()
        self.grow(12)
        logic._trim_exact_memo()
        self.assertEqual(logic.exact_stats(), (8, 8))
        self.assertFalse(logic.save_exact_cache())
        self.assertEqual(saved, self.path.read_bytes())
        logic.reset_exact_memo()
        self.assertTrue(logic._exact_cache_load())
        self.assertEqual(logic.exact_stats(), (4, 4))

    def test_trim_keeps_opening_branches_and_only_publishes_when_coverage_grows(self):
        first = logic._exact_memo[1 << 16] = {17: 1.0, 18: 2.0}
        logic._exact_memo[8 << 16] = {i: 3.0 for i in range(12)}
        logic._exact_states = 14
        self.assertTrue(logic.save_exact_cache())
        logic._trim_exact_memo()
        self.assertEqual(first, {17: 1.0, 18: 2.0})
        self.assertEqual(logic.exact_stats(), (8, 8))
        self.assertFalse(logic.save_exact_cache())
        saved = self.path.read_bytes()
        first[21] = 4.0
        logic._exact_states += 1
        self.assertFalse(logic.save_exact_cache())  # More branches, but still a smaller table.
        self.assertEqual(self.path.read_bytes(), saved)
        self.grow(6)
        self.assertTrue(logic.save_exact_cache())
        logic.reset_exact_memo()
        self.assertTrue(logic._exact_cache_load())
        self.assertEqual(logic._exact_memo[1 << 16], first)

    def test_already_trimmed_v3_can_migrate_after_expanding_its_opening_states(self):
        old = {((8 << logic._EXACT_QSHIFT) | n) << 16: 3.0 for n in range(12)}
        with gzip.open(self.path, "wb") as fp:
            pickle.dump((logic._exact_cache_key(3), old, 7), fp)
        logic.reset_exact_memo()
        with patch.object(logic, "_exact_qstage", [1]*10):
            self.assertTrue(logic._exact_cache_load())
        logic._trim_exact_memo()
        logic._exact_memo[1 << 16] = {1: 7.0}
        logic._exact_states += 1
        self.assertTrue(logic.save_exact_cache())
        logic.reset_exact_memo()
        self.assertTrue(logic._exact_cache_load())
        self.assertEqual(logic.exact_stats(), (7, 7))
        self.assertFalse(logic._exact_cache_state["legacy_trimmed"])

    def test_truncated_bucket_never_installs_a_partial_table(self):
        self.grow(3)
        self.assertTrue(logic.save_exact_cache())
        self.path.write_bytes(self.path.read_bytes()[:-10])
        logic.reset_exact_memo()
        self.assertFalse(logic._exact_cache_load())
        self.assertEqual(logic.exact_stats(), (0, 0))
        self.assertFalse(logic._score_values)

    def test_failed_or_concurrent_publish_preserves_disk_and_does_not_leave_temp(self):
        self.grow(3)
        self.assertTrue(logic.save_exact_cache())
        first = self.path.read_bytes()
        self.grow(2)
        with patch.object(logic.os, "replace", side_effect=PermissionError) as failed:
            self.assertFalse(logic.save_exact_cache())
            failed.assert_called_once()
        self.assertEqual(self.path.read_bytes(), first)
        original = logic.pickle.dump
        def compete(*args, **kwargs):
            original(*args, **kwargs)
            self.path.write_bytes(b"winner")
        with patch.object(logic.pickle, "dump", side_effect=compete):
            self.assertFalse(logic.save_exact_cache())
        self.assertEqual(self.path.read_bytes(), b"winner")
        self.assertFalse(list(self.path.parent.glob("*.tmp")))
