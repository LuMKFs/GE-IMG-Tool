#!/usr/bin/env python3
"""
知识库内容的自检（本地、不需要服务端）。

为什么要有：知识库内容会下发给**所有**客户端 AI，改坏了影响面很大；
而服务端的校验只有导入那一刻能跑到（还要管理员密码 + v2.4.0+ 的部署）。
所以这里把服务端那几条**结构规则**镜像一份，提交前先过：topic 命名、字段字节上限、
常驻体积上限、step 格式、版本号格式。

内容边界（服务端内部信息 / 逆向细节）只做**关键词预检并告警**：判定权在服务端，
本地漏报不算错，误报也不该拦住你 —— 与 `comment write` 的本地校验同一个思路。

规则出处：`GE_Server_new/docker_deploy/app/agent_kb.py:validate_topic` 与
`seeds/KB_GUIDE.md`。

用法：
    py -3 scripts/check-kb.py docs/kb/geimg_kb_import.json [更多文件...]
退出码：0 = 结构全过；1 = 有结构问题（告警不影响退出码）。
"""
import json
import re
import sys
from pathlib import Path

TOPIC_RE = re.compile(r"^[a-z0-9][a-z0-9_]{1,39}$")        # 2~40 位，小写字母/数字/下划线
VERSION_RE = re.compile(r"^\d+\.\d+(\.\d+)?$")

TITLE_MAX = 80
SUMMARY_MAX = 160
CONTENT_MAX = 8192
ALWAYS_PER_TOPIC_MAX = 2048
ALWAYS_TOTAL_MAX = 4096

# 只做提醒：命中这些词的内容在服务端会被**硬拦**（服务端内部信息那一类）
SERVER_HINT_WORDS = (
    "WAF", "nginx", "CDN", "反向代理", "数据库", "数据表", "存储池", "环境变量",
    ".env", "密钥", "token", "docker", "容器", "部署脚本", "接口路径", "路由",
    "管理端", "后台", "审核员", "审核队列", "管理员", "压测", "限流阈值",
    "用户数", "设备数", "服务器节点", "server_nodes",
)
# 逆向/文件格式细节：服务端要求显式放行（allow_sensitive）
IP_HINT_WORDS = ("protobuf", "varint", "字段编码", "路径基础索引", "基础索引", "素材组", "界面控件", "Level =")


def nbytes(s: str) -> int:
    return len(str(s or "").encode("utf-8"))


def check_file(path: Path) -> int:
    problems = 0
    warnings = 0
    print(f"检查 {path}")
    try:
        doc = json.loads(path.read_text(encoding="utf-8"))
    except Exception as exc:  # noqa: BLE001
        print(f"  ✗ JSON 解析失败：{exc}")
        return 1

    topics = doc.get("topics")
    if not isinstance(topics, list) or not topics:
        print("  ✗ 顶层要有非空的 topics 数组")
        return 1
    if doc.get("apply") is not False:
        print("  ⚠ 文件里的 apply 不是 false —— 服务端默认只校验不写库，建议这里也留 false，")
        print("    真正写库时在请求里改成 true（避免误提交整批内容）")
        warnings += 1

    always_total = 0
    seen = set()
    for i, t in enumerate(topics, 1):
        tag = f"[{i}] {t.get('topic', '?')}"
        topic = str(t.get("topic") or "")
        if not TOPIC_RE.match(topic):
            print(f"  ✗ {tag}：topic 只能是 2~40 位小写字母/数字/下划线，且以字母或数字开头")
            problems += 1
        if topic in seen:
            print(f"  ✗ {tag}：topic 重复")
            problems += 1
        seen.add(topic)

        title = str(t.get("title") or "").strip()
        if not title:
            print(f"  ✗ {tag}：title 必填（目录里靠它让 AI 判断要不要取全文）")
            problems += 1
        elif nbytes(title) > TITLE_MAX:
            print(f"  ✗ {tag}：title 超 {TITLE_MAX} 字节（实际 {nbytes(title)}）")
            problems += 1

        summary = t.get("summary")
        if summary and nbytes(summary) > SUMMARY_MAX:
            print(f"  ✗ {tag}：summary 超 {SUMMARY_MAX} 字节（实际 {nbytes(summary)}）")
            problems += 1

        content = str(t.get("content") or "")
        if not content.strip():
            print(f"  ✗ {tag}：content 不能为空")
            problems += 1
        cb = nbytes(content)
        if cb > CONTENT_MAX:
            print(f"  ✗ {tag}：content 超 {CONTENT_MAX} 字节（实际 {cb}）")
            problems += 1

        step = t.get("step")
        if step and not TOPIC_RE.match(str(step)):
            print(f"  ✗ {tag}：step 只能是小写字母/数字/下划线（如 step3_fit）")
            problems += 1

        for field in ("version_min", "version_max"):
            v = t.get(field)
            if v and not VERSION_RE.match(str(v)):
                print(f"  ✗ {tag}：{field} 必须是 1.2.0 这样的版本号")
                problems += 1

        if t.get("always"):
            if cb > ALWAYS_PER_TOPIC_MAX:
                print(f"  ✗ {tag}：常驻单篇不能超 {ALWAYS_PER_TOPIC_MAX} 字节（实际 {cb}）。"
                      "常驻每次会话都注入，太长就拆成「短的常驻 + 按需取的长文」")
                problems += 1
            always_total += cb

        hits = [w for w in SERVER_HINT_WORDS if w.lower() in content.lower()]
        if hits:
            print(f"  ⚠ {tag}：内容里出现 {'、'.join(hits[:4])} —— 服务端可能判为「内部信息」而硬拦，"
                  "先自己确认一遍（判定权在服务端）")
            warnings += 1
        ip_hits = [w for w in IP_HINT_WORDS if w.lower() in content.lower()]
        if ip_hits:
            print(f"  ⚠ {tag}：出现逆向/格式细节词 {'、'.join(ip_hits[:3])} —— 服务端要求 allow_sensitive 才放行")
            warnings += 1

        print(f"  ✓ {tag}：content {cb}B{'（常驻）' if t.get('always') else ''}"
              f"{'，step=' + str(step) if step else ''}")

    if always_total > ALWAYS_TOTAL_MAX:
        print(f"  ✗ 常驻合计超 {ALWAYS_TOTAL_MAX} 字节（实际 {always_total}）")
        problems += 1
    else:
        print(f"  ✓ 常驻合计 {always_total}/{ALWAYS_TOTAL_MAX} 字节，共 {len(topics)} 条")

    print(f"  → 结构问题 {problems} 处，告警 {warnings} 处"
          if (problems or warnings) else "  → 全部通过（含常驻体积）")
    return 1 if problems else 0


def main() -> int:
    if len(sys.argv) < 2:
        print(__doc__)
        return 2
    bad = 0
    for name in sys.argv[1:]:
        bad += check_file(Path(name))
        print()
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
