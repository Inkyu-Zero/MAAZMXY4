"""Export the SurvivalRL single-score actor. Only the offline exporter needs Torch."""
import argparse
from hashlib import sha256
from io import BytesIO
import json
from pathlib import Path
import sys
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
# The recognizer uses short labels. Never infer their order from JSON or OCR similarity.
EVENTS = {
    1: "危险任务 商品买卖必备 冒险前神秘礼物 冒险前没好武器",
    2: "老人摔倒 圣诞老人 飞天大盗 雪莲幼苗 远洋大船 造梦威廉 蓝色水鼠 长安城 玄武门 联盟招人",
    3: "四头虫 登山黑影 朱雀街 彪悍虎精 老者打坐 七仙女 时光之舟 幼童气球 观音邀请加阵营 锦绣峰 十八罗汉 深夜破庙 平安村 童子炼丹 烤机外挂",
    4: "观音vs通天 唐僧受伤 琉璃宫 哮天犬 螺旋地狱 老者下棋 幻境阁",
    5: "通天教主 金之祖巫 木之祖巫 水之祖巫 火之祖巫",
}


def export(training, checkpoint):
    import numpy as np
    import torch
    sys.path[:0] = [str(training), str(ROOT / "agent")]
    from survival.config import data_hash
    from survival.game import ATTR_LABELS, DB, STAGES
    import adventure_logic as logic

    archive = checkpoint.read_bytes()
    meta = json.loads(Path(str(checkpoint) + ".json").read_bytes())
    config = meta["config"]
    if (meta["schema"] != 1 or meta["data_hash"] != data_hash()
            or meta["sha256"] != sha256(archive).hexdigest()
            or (config["objective"], config["pool"], config["floor_attributes"]) != ("single_score", "all41", True)):
        raise ValueError("检查点、题库或训练方式不匹配。")
    with ZipFile(BytesIO(archive)) as z:
        info = json.loads(z.read("data"))
        if info["policy_kwargs"] != {"net_arch": {"pi": [128, 128], "vf": [128, 128]}}:
            raise ValueError("策略网络结构不匹配。")
        weights = torch.load(BytesIO(z.read("policy.pth")), weights_only=True, map_location="cpu")

    arrays = {}
    for i, (layer, shape) in enumerate(zip(
            ("mlp_extractor.policy_net.0", "mlp_extractor.policy_net.2", "action_net"),
            ((128, 295), (128, 128), (4, 128)))):
        for key, param, expected in (("w", "weight", shape), ("b", "bias", shape[:1])):
            data = weights[f"{layer}.{param}"].numpy()
            if data.shape != expected or data.dtype != np.float32 or not np.isfinite(data).all():
                raise ValueError(f"无效的策略参数 {layer}.{param}")
            arrays[f"{key}{i}"] = data

    by_id = {f"{st}{n:03d}": label for st, labels in EVENTS.items()
             for n, label in enumerate(labels.split(), 1)}
    events = logic.load_events()
    names = [by_id[qid] for qid in DB.ids]
    roles = ["小玉" if name == "玉兔" else name for name in DB.characters]
    if set(names) != set(events) or len(names) != 41 or len(roles) != 7:
        raise ValueError("题目或角色不完整。")
    for role, initial in zip(roles, DB.characters.values()):
        if dict(zip(ATTR_LABELS, initial)) != logic.CHARACTERS[role]:
            raise ValueError(f"角色初值不一致 {role}")
    req = np.zeros((41, 4, 6), np.int16)
    success = np.zeros_like(req)
    failure = np.zeros_like(req)
    scores = np.zeros((41, 4, 2), np.int16)
    for i, (name, qid) in enumerate(zip(names, DB.ids)):
        if events[name]["stage"] != int(qid[0]):
            raise ValueError(f"题目阶段不匹配 {name}")
        opts = logic.get_options(events[name])
        for j, choice in enumerate(DB.questions[qid]["choices"]):
            for k, value in choice.requirements:
                if value < 1:
                    raise ValueError("预期非零属性门槛。")
                req[i, j, k] = value
            success[i, j] = choice.success_delta
            failure[i, j] = choice.fail_delta
            scores[i, j] = choice.success_score, choice.fail_score
            opt = opts[j]
            def changes(values):
                return {k: v for k, v in zip(ATTR_LABELS, values) if v}
            conditions = {ATTR_LABELS[k]: v for k, v in choice.requirements if (k, v) not in ((0, 1), (0, 99))}
            # Always-fail actions still include their nominal success delta in the observation.
            never = (0, 99) in choice.requirements
            if (never != opt.always_fail or conditions != (opt.require or {})
                    or (not never and changes(choice.success_delta) != opt.success)
                    or changes(choice.fail_delta) != opt.fail):
                raise ValueError(f"选项顺序或规则不一致 {name} {j}")
    payload = BytesIO()
    np.savez_compressed(payload, **arrays, roles=roles, attrs=ATTR_LABELS, names=names,
                        stages=[int(qid[0]) for qid in DB.ids], turns=np.array(STAGES) + 1,
                        requirements=req, success=success, failure=failure, scores=scores,
                        checkpoint=meta["sha256"], steps=meta["steps"])
    return payload.getvalue()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("training", type=Path, help="SurvivalRL project")
    parser.add_argument("--checkpoint", type=Path, help="default runs/baseline/best.zip")
    parser.add_argument("--output", required=True, type=Path, help="new .npz file")
    args = parser.parse_args()
    raw = export(args.training, args.checkpoint or args.training / "runs/baseline/best.zip")
    with args.output.open("xb") as output:
        output.write(raw)
    from adventure_policy import load_data, rules_digest
    print(f"{len(raw):,} bytes  MODEL_SHA256 {sha256(raw).hexdigest()}")
    print(f"RULES_SHA256 {rules_digest(load_data())}")
