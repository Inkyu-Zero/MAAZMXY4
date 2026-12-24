"""SurvivalRL baseline. Deterministic CPU inference, loaded only when selected."""
from functools import lru_cache
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import json

from adventure_logic import CHARACTERS, Decision, load_data

MODEL = Path(__file__).parent / "data" / "adventure_baseline.npz"
MODEL_SHA256 = "b885c14c8bdaecdc32386e79d52104bb785121731d55abb2351071651f2ae0f2"
RULES_SHA256 = "4bc15da50a72db08f5b09f7739719046a09b563574ff97c747c2fdf7c30c4b01"


def rules_digest(data):
    """Ignore author notes and formatting. Pin action order, scoring, roles and transitions."""
    events = {}
    for name, event in data["events"].items():
        options = [[opt.get(k) for k in ("text", "require", "success", "fail", "always_fail")]
                   for opt in event["options"]]
        events[name] = [event["stage"], options]
    rules = [CHARACTERS, data["_meta"]["stages"], events]
    return sha256(json.dumps(rules, ensure_ascii=False, separators=(",", ":"), sort_keys=True).encode()).hexdigest()


def verify_model(raw, data):
    if sha256(raw).hexdigest() != MODEL_SHA256:
        raise ValueError("生存大冒险强化学习模型与当前助手版本不符。")
    try:
        digest = rules_digest(data)
    except (KeyError, TypeError, AttributeError) as exc:
        raise ValueError("生存大冒险题库格式无效。") from exc
    if digest != RULES_SHA256:
        raise ValueError("生存大冒险强化学习模型与题库规则不符。")


class SurvivalPolicy:
    def __init__(self, raw):
        import numpy as np
        verify_model(raw, load_data())
        with np.load(BytesIO(raw), allow_pickle=False) as data:
            self.events = {name: i for i, name in enumerate(data["names"].tolist())}
            self.roles = {name: i for i, name in enumerate(data["roles"].tolist())}
            self.attrs = data["attrs"].tolist()
            self.turns = data["turns"]
            self.stages = data["stages"]
            self.steps = int(data["steps"])
            self.layers = tuple((data[f"w{i}"], data[f"b{i}"]) for i in range(3))
            self.req, self.success, self.failure, self.scores = (
                data[k] for k in ("requirements", "success", "failure", "scores"))

        # Observation v1. Build the immutable per-event fields once.
        self.static = np.zeros((41, 295), dtype=np.float32)
        for i, stage in enumerate(self.stages):
            row = self.static[i]
            row[6 + i] = 1
            row[88:129] = self.stages == stage
            row[146] = 1  # first day of a single-score run
            row[155] = 1  # single_score objective
            row[158] = 1  # floor non-health attributes at zero
            features = row[159:].reshape(4, 34)
            features[:, :6] = self.req[i] / np.where(self.req[i] == 99, 100, 10)
            features[:, 6:12] = self.req[i] != 0
            features[:, 12:18] = self.success[i] / 10
            features[:, 18:24] = self.failure[i] / 10
            features[:, 24:26] = self.scores[i] / 100

    def observation(self, event, attrs, question, role, answered, total):
        import numpy as np
        i = self.events[event]
        stage = self.stages[i]
        if not 0 <= question < len(self.turns) or self.turns[question] != stage:
            raise ValueError("题号与题目阶段不一致。")
        row = self.static[i].copy()
        values = np.array([attrs[key] for key in self.attrs], dtype=np.float32)
        row[:6] = values / 20
        # question_for_event already registered the current question. Training
        # only includes prior draws in the same stage.
        for other in answered.get(int(stage), ()):
            if other != event and other in self.events and self.stages[self.events[other]] == stage:
                row[47 + self.events[other]] = 1
        row[129 + question] = 1
        if role in self.roles:
            row[139 + self.roles[role]] = 1
        row[153:155] = (total / 700, total / 100)
        features = row[159:].reshape(4, 34)
        requirements = self.req[i]
        checks = (requirements == 0) | (values >= requirements)
        checks[:, 0] = (requirements[:, 0] == 1) | ((requirements[:, 0] != 99) & checks[:, 0])
        passed = checks.all(axis=1)
        after = values + np.where(passed[:, None], self.success[i], self.failure[i])
        np.maximum(after[:, 1:], 0, out=after[:, 1:])
        features[:, 26] = passed
        features[:, 27:33] = after / 20
        features[:, 33] = np.where(passed, self.scores[i, :, 0], self.scores[i, :, 1]) / 100
        return row

    def logits(self, row):
        import numpy as np
        # Single-vector products avoid spawning a BLAS thread pool per choice.
        for i, (weights, bias) in enumerate(self.layers):
            row = np.einsum("ij,j->i", weights, row) + bias
            if i < 2:
                np.tanh(row, out=row)
        return row

    def choose(self, events, event, attrs, question, role, answered, total):
        import numpy as np
        row = self.observation(event, attrs, question, role, answered, total)
        index = int(self.logits(row).argmax())
        feature = row[159:].reshape(4, 34)[index]
        passed = bool(feature[26])
        after = np.rint(feature[27:33] * 20).astype(int)
        changes = {key: int(value) - attrs[key] for key, value in zip(self.attrs, after)
                   if value != attrs[key]}
        return Decision(event=event, index=index, text=events[event]["options"][index]["text"],
                        will_succeed=passed, gains=changes, score=round(float(feature[33]) * 100),
                        plan="rl", reason="强化学习（PPO）根据当前六维和本局已答题目选择。")


@lru_cache(maxsize=1)
def load_policy():
    return SurvivalPolicy(MODEL.read_bytes())
