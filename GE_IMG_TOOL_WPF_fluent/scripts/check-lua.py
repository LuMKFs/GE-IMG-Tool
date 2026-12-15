#!/usr/bin/env python3
"""
生成出来的 Lua 结构检查（轻量，不需要 lua 解释器）。

为什么需要：图元数据是**拼**进 Lua 的（沙箱没有 io.*，必须内联），
拼接出错不会报错，只会生成一段跑不起来的脚本：
 - 头部注释与正文黏在一起（`]]-- ====`）——真出现过；
 - `function`/`if`/`for` 与 `end` 不平衡；
 - 括号、大括号不配对；
 - 占位符 `__CFG__` / `__RAW__` 没被替换。

这不是完整的 Lua 解析器，只做上面这几类结构检查——足以拦住拼接类错误。
用法：py -3 scripts/check-lua.py <文件> [<文件> ...]
"""
import re
import sys


def strip_comments_and_strings(src: str) -> str:
    """逐字符扫描，去掉注释与字符串字面量（保留换行以便报行号）。"""
    out = []
    i, n = 0, len(src)
    while i < n:
        c = src[i]
        if c == '-' and src.startswith('--', i):
            if src.startswith('--[[', i):
                end = src.find(']]', i + 4)
                end = n if end < 0 else end + 2
                out.append('\n' * src.count('\n', i, end))
                i = end
            else:
                end = src.find('\n', i)
                end = n if end < 0 else end
                out.append('\n' * src.count('\n', i, end))
                i = end
            continue
        if c in ('"', "'"):
            quote, j = c, i + 1
            while j < n:
                if src[j] == '\\':
                    j += 2
                    continue
                if src[j] == quote:
                    break
                j += 1
            out.append(quote * 2)
            i = j + 1
            continue
        out.append(c)
        i += 1
    return ''.join(out)


def check(path: str) -> int:
    src = open(path, encoding='utf-8').read()
    code = strip_comments_and_strings(src)

    print(f"检查 {path}")
    problems = 0

    if '__CFG__' in src or '__RAW__' in src or '__PACK__' in src:
        print("  ✗ 还有未替换的占位符（__CFG__ / __RAW__ / __PACK__）")
        problems += 1

    # GPSS 紧凑包自洽性（不需要 lua 解释器就能查的那几条）
    if 'local PACK = {' in src:
        if 'local BLOB = {' not in src:
            print("  ✗ 有 PACK 但没有 BLOB（生成器漏了数据块？）")
            problems += 1
        else:
            blob_part = src.split('local BLOB = {', 1)[1].split('\n}', 1)[0]
            chunks = re.findall(r'"([^"]*)"', blob_part)
            blob = ''.join(chunks)
            alpha = ("!#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ"
                     "[]^_`abcdefghijklmnopqrstuvw")
            bad = sorted({c for c in blob if c not in alpha})
            if bad:
                print(f"  ✗ BLOB 里有字母表外的字符: {bad[:8]}")
                problems += 1
            if len(blob) % 5:
                print(f"  ✗ BLOB 长度 {len(blob)} 不是 5 的倍数（base85 每组 5 字符）")
                problems += 1
            pack_part = src.split('local PACK = {', 1)[1].split('}', 1)[0]
            m = re.search(r'count\s*=\s*(\d+)', pack_part)
            if not m or int(m.group(1)) <= 0:
                print("  ✗ PACK.count 缺失或非正")
                problems += 1
            if 'version = 1' not in pack_part:
                print("  ✗ PACK.version 不是 1（解码器只认 1）")
                problems += 1

    # 头部注释与正文黏连：`]]` 后紧跟非空白
    for num, line in enumerate(src.split('\n'), 1):
        if ']]' in line and line.strip().startswith(']]') and line.strip() != ']]':
            print(f"  ✗ 第 {num} 行：多行注释收尾后紧跟别的内容（拼接漏了换行？）: {line[:60]}")
            problems += 1

    pairs = {'(': ')', '{': '}', '[': ']'}
    closes = {v: k for k, v in pairs.items()}
    stack = []
    line_no = 1
    for ch in code:
        if ch == '\n':
            line_no += 1
        elif ch in pairs:
            stack.append((ch, line_no))
        elif ch in closes:
            if not stack or stack[-1][0] != closes[ch]:
                print(f"  ✗ 第 {line_no} 行：'{ch}' 没有对应的 '{closes[ch]}'")
                problems += 1
                break
            stack.pop()
    if stack:
        ch, ln = stack[-1]
        print(f"  ✗ 第 {ln} 行的 '{ch}' 没有闭合")
        problems += 1

    # 块结构：function / if / for / while / 裸 do / repeat 各需要一个收尾
    # （for/while 自带的 do 不额外算；repeat 的收尾是 until 而不是 end）
    opens = len(re.findall(r'\bfunction\b', code))
    ifs = len(re.findall(r'\bif\b', code))
    fors = len(re.findall(r'\bfor\b', code))
    whiles = len(re.findall(r'\bwhile\b', code))
    dos = len(re.findall(r'\bdo\b', code))
    repeats = len(re.findall(r'\brepeat\b', code))
    untils = len(re.findall(r'\buntil\b', code))
    ends = len(re.findall(r'\bend\b', code))
    bare_do = max(0, dos - fors - whiles)      # 裸 do ... end 块
    expect_end = opens + ifs + fors + whiles + bare_do + repeats
    if expect_end != ends + untils:
        print(f"  ✗ 块结构不平衡：function {opens} + if {ifs} + for {fors} + while {whiles} "
              f"+ do {bare_do} + repeat {repeats} = {expect_end}，"
              f"但收尾有 end {ends} + until {untils} = {ends + untils} 个")
        problems += 1
    else:
        print(f"  ✓ 块结构平衡（function {opens} / if {ifs} / for {fors} / while {whiles} "
              f"/ do {bare_do} / end {ends}）")

    print("  ✓ 括号与占位符正常" if problems == 0 else f"  → {problems} 处问题")
    return problems


if __name__ == '__main__':
    if len(sys.argv) < 2:
        print(__doc__)
        sys.exit(2)
    total = sum(check(p) for p in sys.argv[1:])
    sys.exit(1 if total else 0)
