"""Append the reviewed V59.6 PC entry to an existing catalogue and behavior file.

Use the original offline 4399 index/article, the supplied mechanism handbook
and the archived game files. No client, web requests or other profiles edited.
"""
import argparse
import json
from pathlib import Path
import xml.etree.ElementTree as ET

from amf_xml_records import read_records
from build_boss_behaviors import fields, node, sha
from enrich_game_catalog import BASE, STATS
from import_game_catalog import article_facts, index_entries
from unpack_game_config import unpack


ENTRY = '4399-1017744'
CONFIG = 'assets/data/cg1_20261221_1.swf'
CLIMB = 'assets/map/liuyu201_moyinyougu.dat'
ARENA = 'assets/map/liuyu201_moyinyougu_BOSS.dat'
CONFIG_SHA = '51bf0b89e8d2038bd32bd5afb52f2e34d0cbf8d6ddc95ec0c245eb5069266604'
MANUAL_SHA = 'e1656860a465e5559d7ddcde89faf7ff9817907c75ffd53c4bc3e46852c29f52'
REVIEWED = '2026-12-26'


def checked(path, expected):
    data = path.read_bytes()
    if sha(data) != expected:
        raise ValueError(f'Unreviewed V59.6 source: {path.name}')
    return data


def make_entry(index, article, monster, stage, arena):
    source, = [item for item in index_entries(index, 'boss') if item['id'] == ENTRY]
    if (source['name'], source['subtype']) != ('香音神', '主线BOSS'):
        raise ValueError('Unexpected 4399 index entry')
    source.pop('icon_url', None)
    entry = article_facts(article, source)
    # Keep the guide and the manual distinct, especially the gauge's scale,
    # shield depletion and the difference between configured and selected zones.
    guide = {
        '弦月流音': '月牙沿目标方向飞行，遇墙折返。',
        '弦月流音提升版': '连续发射两道大小和速度不同的月牙。',
        '回眸迷香': '瞬移至角色身边留下香雾。命中会让心神值继续向当前一端变化。',
        '散花留香': '三处莲花依次爆开，残留花阵也会影响心神值。',
        '妙音御香': '依据心神值切换场景、加快变化或封住一座香炉。',
        '五音择一': '按头顶字寻找对应区域躲避全场伤害。图鉴列出五音，V59.6 手册仅确认三项参与抽取。',
        '妙香霓裳': '剩余生命降至 65% 和 30% 时各有一个分支。躲避地柱与横波，余盾会触发天衣散华。图鉴称攻击也能扣盾，手册未确认这一点。',
        '香影代身': '受击保护可能触发分身。手动切换香炉可让本体重新出现。',
        '幻香沉梦': '迷幻值触顶时，场内仕女可能加入战斗。',
    }
    names = [s['name'].split('（')[0] for s in entry['skills']]
    if (names != list(guide) or entry['published'] != '26-12-24' or
            {f['label']: f['value'] for f in entry['facts']} != {'出没点': stage['name'], '掉落材料': '幻响防具制作书'}):
        raise ValueError('Review changed article before updating the summary')
    entry['skills'] = [dict(name=k, description=v) for k, v in guide.items()]
    entry['facts'].extend([
        dict(label='关卡掉落（客户端配置）', value=stage['dropName']),
        dict(label='过关提示（V59.6 机制手册）',
             value='在香炉旁按住 W 约半秒可切景、破分身。五音看头顶字，宫去左上，羽去左下，商去中上。'),
    ])
    stats = [dict(label=label, value=monster[key]) for key, label in STATS.items()
             if monster.get(key) not in (None, '', '0', '-1')]
    stats.append(dict(label='单人基础保护值', value=monster['protectPoint']))
    entry.update(references=[
        dict(title='4399 官方电脑版图鉴', url=entry['source_url'], kind='official', date=entry['published']),
        dict(title='官方客户端配置（V59.6 基准值）', url=BASE+CONFIG, kind='client', date='2026-12-21'),
    ], config_variants=[dict(id=monster['id'], level=monster['level'], locations=[arena['name']], stats=stats)],
        wiki_facts=[])
    return entry


def build_evidence(raw, climb, arena):
    result = []

    def add(key, title, file, locator, pages):
        if file in raw:
            data, url, original = raw[file], BASE+CONFIG, CONFIG_SHA
        else:
            data = {CLIMB: climb, ARENA: arena}[file]
            url, original = BASE+file, sha(data)
        result.append(dict(id='v596-'+key, title=title, version='电脑版 V59.6 · 2026-12-24',
                           locator=f'{Path(file).name} · {locator}。机制手册第 {pages} 页',
                           sha256=sha(data), source_sha256=original, url=url))

    add('dungeon', '魔音幽谷 · 两个场次', 'Dungeon.xml', '66、1053', '1–2')
    add('climb', '爬谷场 · 香炉与刷怪', CLIMB, 'xl_y1 至 xl_y7、CreateMonsterTrigger', '2、4')
    add('arena', '首领场 · 香炉与五音区域', ARENA, 'bg1r_xl、bg1x_xl、wudi_0 至 wudi_4', '2、8、11')
    add('monster', '角色和召唤物', 'Monster.xml', '4280、4283 至 4287、4291', '1、4、7')
    add('ai', '香音神 · 出招条件', 'MAi.xml', '20420', '3、5–10')
    add('actions', '血量、冷却与后续动作', 'Behavior.xml', 'GetHp、GetAttCD、GotoAttack、GotoSkill、GotoAway', '3、5–10')
    add('buff', '心神、减速与保护效果', 'Buff.xml', '魔音幽谷、腰鼓男、琵琶女、香音神', '3–4、8、10')
    add('basic', '弦月流音与独立伤害', 'Skill.xml.amf', '2202011 至 2202013', '5')
    add('field', '香雾、花阵与御香', 'Skill.xml.amf', '2202021 至 2202023、2202026、2202027', '3、6')
    add('clone', '香影代身与两种天衣散华', 'Skill.xml.amf', '2202014 至 2202016', '7、10')
    add('notes', '五音择一', 'Skill.xml.amf', '2202024', '8、11')
    add('shield', '妙香霓裳与衍生弹体', 'Skill.xml.amf', '2202025、2202030、2202031', '9–10')
    add('maids', '三类仕女的出场和攻击', 'Skill.xml.amf', '2202041/42、2202051/52、2202061/62', '7、11')
    add('enemies', '腰鼓男与琵琶女', 'Skill.xml.amf', '2202071/72、2202101 至 2202103', '4')
    return result


def branch(title, text, sources, children=()):
    return node(title, text, ['v596-'+k for k in sources.split()], children)


def stage_mechanics():
    return branch('魔音幽谷 · 爬谷与香炉', '通过金蟾宝宫后，从谷底向右上方攀登，再进入独立的首领场。', 'dungeon climb', [
        branch('切换现实与迷幻', '在香炉范围内连续按住 W 约 0.5 秒。松开或走出范围会重新计时。每座香炉独立冷却 3 秒。切景会改变平台、障碍和心神变化方向。', 'climb arena'),
        branch('七座香炉与挡板', 'W2、W3、W6 清除下层现实挡板。W4 还能清掉中层两态挡板，W5 再清上层迷幻挡板。W1、W7 只切景。', 'climb'),
        branch('四段爬升 · 每段两波', '每波 6 个出生点，清完再出下一波。地图合计 34 名腰鼓男、14 名琵琶女，关卡总表则各记 24 名。两者合计均为 48 名，不含活动额外刷怪。', 'dungeon climb', [
            branch('腰鼓男 · 擂鼓与震音波', '擂鼓第 10 帧近身挥击。震音波第 8 帧蓄力，第 19 帧扩散，命中后 4 秒内耗蓝增加 5%。两招各最多命中 2 次。', 'monster enemies buff'),
            branch('琵琶女 · 弦音与音弹', '弦音从第 51 帧起每隔 5 帧生成一个音符，共 5 个。音弹分三轮发射 1、2、3 发，每层减速 10%，持续 5 秒。叠至 3 层改为方向反转 2 秒。', 'monster enemies buff'),
        ]),
        branch('首领场 · 三座香炉', '香炉分布在左下、中上、右下。分身出现时可手动触发任意一座破除分身。强制切景没有这个效果。', 'arena clone'),
    ])


def gauge():
    return branch('心神值 · 七档效果', '图鉴使用 −100 至 100 刻度。下列数值均按手册的 0 至 100 内部刻度。两场各从 50 起步，双人共用数值。现实每秒加 2，迷幻每秒减 2。', 'buff dungeon', [
        branch('0 至 34 · 提高伤害，也更易受伤', '11 至 34 时输出增加 25%，承伤增加 10%。1 至 10 时输出增加 40%，承伤增加 20%，每秒损失约 1.5% 生命上限。', 'buff'),
        branch('35 至 65 · 平稳区', '本关不附加额外状态。换档后上一档的效果移除。', 'buff'),
        branch('66 至 99 · 回魔或减速', '66 至 89 时回魔属性增加 50%，耗蓝增加 5%。90 至 99 时移速和跳跃参数各降低 40%。', 'buff'),
        branch('到达端点', '归零时按生命上限的 20% 扣血，随后回到约 30。到 100 时扣除魔法上限的 20%，检查仕女召唤，随后回到约 70。两端均不会自动反向。', 'buff maids'),
        branch('妙音御香 · 生命不高于 70%', '冷却 20 秒。0 至 30 时强制切景。31 至 50 时沿原方向加速 50%，约持续 5 秒。51 至 100 时封印距 1P 最近的香炉 5 秒，1P 不在场时才按 2P 的位置选取。', 'field ai actions'),
    ])


def attacks():
    return branch('选择行动 · 香音神', '技能表名为乾闼婆。血量和冷却决定可选分支，实际出招还受当前动作影响。', 'ai actions monster', [
        branch('巡逻、追击与退避', '没有威胁时可巡逻等待，锁定目标后可追击。回眸迷香、散花留香、妙音御香和五音择一之后，配置还安排了等待、靠近至普攻范围、普攻和退避。', 'ai actions'),
        branch('弦月流音 · 全程可用', '第 12 帧瞄准并发射穿透月牙，持续 1.5 秒，碰墙折返。最多命中 2 次，间隔至少 334 毫秒。水平左右各 400、纵向 −100 至 150 是 AI 选招范围，不代表伤害区域。', 'ai basic'),
        branch('弦月流音二段 · 生命不高于 95%', '冷却 3 秒，独立选招，无需先命中普通版。第 19 帧发慢弹，持续 4 秒。第 29 帧发快弹，持续 3 秒，碰墙折返。', 'basic ai actions'),
        branch('回眸迷香 · 生命不高于 95%', '冷却 12 秒。第 8 帧瞬移，第 13 帧放香，香雾残留约 3 秒。每次残留伤害命中，现实加 10 点，迷幻减 10 点。', 'field ai actions'),
        branch('散花留香 · 生命不高于 80%', '冷却 15 秒。第 24、30、36 帧依次落在左下、中上、右下香炉区。花阵持续约 4 秒。每次残留伤害命中，现实加 8 点，迷幻减 8 点。', 'field ai actions arena'),
        branch('两种残留伤害', '按命中时的场景决定增减。香雾和花阵的基础系数均为 0.5，间隔 966 毫秒，各自上限 4 次。实际次数受停留时间和碰撞影响。', 'field'),
    ])


def summons():
    return branch('香影代身与幻香沉梦', '受击保护触发分身。心神值触顶时才检查仕女召唤，切景不会直接清除仕女。', 'monster clone maids', [
        branch('保护值与分身', '单人基础保护阈值为 10 万，按技能累计，连续使用同一技能会增加贡献。达到阈值后约有 2 秒保护无敌。代身动作第 24 帧约有一半概率生成分身，本体随后隐藏并暂停行动。', 'monster clone'),
        branch('天衣散华 · 分身版', '手动切景可以提前破除分身。分身受伤计数达到 11 次后会自行施放天衣散华，动作结束时消失。该技能基础系数为 10，不套用本体的八向弹道和余盾倍率。', 'clone arena'),
        branch('仕女召唤 · 心神值达到 100', '上一批已解除时，按首领剩余生命决定组合。65% 至 100% 出持花，31% 至 60% 出持花和妙音，0% 至 30% 再加舞袖。60% 与 65% 之间、30% 与 31% 之间没有匹配分支。', 'monster maids', [
            branch('持花仕女 · 左侧', '以飞花出场。拂花第 37 帧发出纵向弹体，最多命中 2 次，间隔 1 秒。', 'monster maids'),
            branch('妙音仕女 · 右侧', '以弦音出场，与琵琶女的同名技能记录不同。拨弦在第 13 和 39 帧发射弹体，最多命中 2 次。', 'monster maids'),
            branch('舞袖仕女 · 上方', '以旋舞出场。挥袖为近身攻击，最多命中 1 次，硬直参数 334 毫秒。三类仕女的基础生命均为 35 万，攻击均为 5,760。', 'monster maids'),
        ]),
    ])


def notes(arena):
    # Clip map triggers to the arena. The glyph coordinates are not the hitboxes.
    zones = []
    for i, name in enumerate(['宫 · 左上', '羽 · 左下', '商 · 中上', '徵 · 右下', '角 · 右上']):
        obj = arena.find(f".//object[@name='wudi_{i}']")
        x, y, w, h = (int(obj.get(k)) for k in ('x', 'y', 'width', 'height'))
        bounds = f'x {max(0,x)} 至 {min(1200,x+w)}，y {max(0,y)} 至 {min(800,y+h)}。'
        zones.append(branch(name + ('（本版未参与抽取）' if i >= 3 else ''), bounds, 'arena notes'))
    return branch('五音择一 · 生命不高于 65%', '冷却 30 秒。图鉴列出五音，手册在 V59.6 只查到宫、羽、商参与抽取。看头顶字进入对应区域并留在里面。', 'notes arena ai actions', [
        branch('提示与判定', '约第 25 帧出现提示，第 28 帧显示头顶字，第 112 帧起检查范围。看到头顶字后约有 2.8 秒。区域外面临攻击倍率 8 的真实伤害。', 'notes arena'),
        branch('判定矩形 · 左上角为原点', '横向向右、纵向向下。角色或坐骑进入生效区域就获得无敌，停留时每 0.5 秒刷新，离开即移除。文字提示点和区域边界分开计算。', 'arena notes', zones),
    ])


def shield():
    return branch('妙香霓裳 · 65% 与 30% 两个阶段', '两条分支各自冷却 999 秒。初始盾值 50 万，优先躲开横波和两排地柱。', 'shield ai actions', [
        branch('横波与地柱', '第 65 帧向左发波，第 80、125 帧分别生成一排地柱，第 170 帧向右发波。两排分居相反半场，各 3 根，与本体水平相距 100、300、500。地柱生成后约第 24 至 40 帧有判定。', 'shield'),
        branch('扣盾看命中记录', '手册按每个弹体消失时的记录结算。未命中扣 10 万，有命中扣 2 万。同排三柱共用记录，两道横波各自独立。图鉴另提到受击会扣盾，静态分析未确认普通攻击可直接扣盾。', 'shield'),
        branch('时序与示例', '若两排都记为命中、两波均未命中，8 个弹体全部结算后余盾 18 万。动作共 188 帧，最后一道横波可能晚于判盾才消失。', 'shield'),
        branch('破盾成功', '动作结束时盾值不高于 0，首领进入 10 秒易伤，受伤增加 10%。', 'shield buff'),
        branch('余盾反击 → 天衣散华 · 本体版', '仍有余盾时，首领的魂击率属性增加 0.5，持续 10 秒。第 24 帧向八个方向发射弹体。真实伤害基础项为攻击 × 0.13 × 10，再乘以余盾系数。', 'shield buff clone', [
            branch('余盾系数', '按伤害结算时的盾值计算，系数为 1 + 剩余盾值 ÷ 100,000。例如余盾 18 万时为 2.8 倍。', 'clone shield'),
        ]),
    ])


def build(args):
    checked(args.manual, MANUAL_SHA)
    raw = unpack(checked(args.assets/CONFIG, CONFIG_SHA))
    climb = checked(args.assets/CLIMB, '9c6fc55c324b6a984f77a47835245252fda8a4eec939c770ffe3cef98d983637')
    arena = checked(args.assets/ARENA, '276cf73acf3ea7964c3298c251918ec3d5c41b328b08aa8f8016a171cc277cdf')
    monsters = {r.findtext('id'): fields(r) for r in ET.fromstring(raw['Monster.xml'])}
    levels = {r.findtext('id'): fields(r) for r in ET.fromstring(raw['Dungeon.xml'])}
    boss = monsters['4283']
    if (levels['66']['nextId'], levels['1053']['bossId'], boss['aiId'], boss['name']) != ('1053', '4283', '20420', '香音神'):
        raise ValueError('Unexpected stage or monster')
    skills = read_records(raw['Skill.xml.amf'])
    if skills[boss['effect4']].findtext('name') != '乾闼婆-五音择一':
        raise ValueError('Unexpected skill variant')
    entry = make_entry(args.index.read_bytes(), args.article.read_bytes(), boss, levels['66'], levels['1053'])
    profile = dict(entry_id=ENTRY, monster_ids=[boss['id']], scope='主线普通难度 · 魔音幽谷与香音神',
                   version='电脑版 V59.6 · 2026-12-24 机制手册与客户端配置 · 未实战复核',
                   summary='手册依据本机缓存静态分析。时间按每秒 30 帧估算，实际命中、双人结算与末道横波的判盾时序未实战复核。',
                   handbook_sha256=MANUAL_SHA,
                   roots=[stage_mechanics(), gauge(), attacks(), summons(), notes(ET.fromstring(arena)), shield()])
    evidence = build_evidence(raw, climb, arena)
    used = set()

    def visit(n):
        used.update(n['evidence_ids'])
        for child in n['children']:
            visit(child)

    for root in profile['roots']:
        visit(root)
    if used != {e['id'] for e in evidence}:
        raise ValueError('Unresolved or orphaned reference')
    return entry, profile, evidence


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ('index', 'article', 'manual', 'assets', 'database', 'output'):
        parser.add_argument('--'+key, type=Path, required=True)
    args = parser.parse_args()
    if args.database.resolve() == args.output.resolve():
        parser.error('Use a separate staging directory')
    entry, profile, evidence = build(args)
    catalog = json.loads((args.database/'catalog.json').read_text(encoding='utf8'))
    behavior = json.loads((args.database/'boss-behaviors.json').read_text(encoding='utf8'))
    # Do not relabel the older client snapshot or import the unreviewed variants.
    catalog['entries'] = sorted([e for e in catalog['entries'] if e['id'] != ENTRY] + [entry], key=lambda e: e['id'])
    behavior['profiles'] = [p for p in behavior['profiles'] if p['entry_id'] != ENTRY] + [profile]
    replaced = {e['id'] for e in evidence}
    behavior['evidence'] = [e for e in behavior['evidence'] if e['id'] not in replaced] + evidence
    args.output.mkdir(parents=True, exist_ok=True)
    for name, doc in [('catalog', catalog), ('boss-behaviors', behavior)]:
        doc['checked_on'] = max(doc['checked_on'], REVIEWED)
        (args.output/(name+'.json')).write_text(json.dumps(doc, ensure_ascii=False, indent=2)+'\n',
                                                encoding='utf8', newline='\n')


if __name__ == '__main__':
    main()
