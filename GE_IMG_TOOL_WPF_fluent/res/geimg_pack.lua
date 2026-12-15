--[[ ============================================================================
     GEIMG PACK (GPSS) —— 沙箱侧解码器

     只用算术（+ - * / math.floor %），**不用位运算**：
       · 规避 Lua 5.3 整数/浮点子类型的坑（`3` 与 `3.0` 在某些接口上不等价）
       · 区间编码器内部量都 < 2^40，double 精确表示，结果与整数实现逐位一致
       · 因此同一份代码在 5.1 / 5.2 / 5.3 / 5.4 下语义相同

     设计：
       · 一条码流、只向前走 → 可以「每帧解 40 个」，不必一次解完
       · 自适应二进制区间编码（LZMA 式），模型槽位 ~1.7 万，加载时建一次
       · 量化：位置 q_pos、尺寸 q_size（源图像素）；旋转位宽随尺寸自适应
       · 圆：h:=w、rot:=0 免码；e/l 归一化到 θ∈[0,90)，(w,h,θ)~(w,h,θ+180)~(h,w,θ+90)

     用法：
       local pack = Gpss.new{ blob = BLOB, count = 300, q_pos = 0.5, q_size = 0.25, ... }
       local s = pack:next()        -- nil 表示解完
     ============================================================================ ]]

local Gpss = {}
Gpss.version = 1

local fl = math.floor
local PROB_INIT = 1024       -- 11 位概率，初值 0.5
local HALF = 2048
local MOVE = 5
local TOP = 16777216         -- 2^24
local MOD = 4294967296       -- 2^32
local TYPES = { "circle", "ellipse", "line" }

-- 2 的幂表（整数，避免 ^ 返回浮点）
local POW2 = {}
do
  local v = 1
  for i = 0, 40 do POW2[i] = v; v = v * 2 end
end

-- base85 字母表：可打印 ASCII 去掉 " 和 \（与生成端逐字符一致）
local ALPHA85 = "!#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_`abcdefghijklmnopqrstuvw"
local IDX85 = {}
for i = 1, #ALPHA85 do IDX85[ALPHA85:sub(i, i)] = i - 1 end

local function bitlen(v)
  local n = 0
  while v > 0 do v = fl(v / 2); n = n + 1 end
  return n
end

-- 大端 nb 字节
local function be_bytes(v, nb)
  local out = {}
  for k = nb, 1, -1 do
    out[k] = string.char(v % 256)
    v = fl(v / 256)
  end
  return table.concat(out)
end

-- 解一段 base85（长度必须是 5 的倍数；每 5 字符 → 4 字节）
local function decode85(s)
  local len = #s
  if len % 5 ~= 0 then
    error("GPSS: base85 长度必须是 5 的倍数，实际 " .. len)
  end
  local out, n, i = {}, 0, 1
  while i <= len do
    local v = 0
    for k = 0, 4 do
      local ch = s:sub(i + k, i + k)
      local c = IDX85[ch]
      if c == nil then
        error("GPSS: base85 字母表外的字符 " .. string.format("%q", ch) .. " @" .. (i + k))
      end
      v = v * 85 + c
    end
    i = i + 5
    n = n + 1
    out[n] = be_bytes(v, 4)
  end
  return table.concat(out)
end

-- 整串解码（小数据 / 测试用；大数据请走 make_reader）
local function from85(s)
  return decode85(s)
end

-- 流式字节源。
-- **为什么不能整段拼接**：沙箱里 table.concat 一整段 67K 字符的 base85 会直接报
-- `table.concat result too large`（实测于原神千星奇域，见验收报告 R3→R4 的修复）。
-- 所以解码端改成按「行」惰性解码：数据块的每行 ≤100 字符（→ ≤80 字节），
-- 用到哪块解哪块，全程不产生大字符串。
-- src 可以是整串，也可以是字符串表（推荐：导出脚本传的就是表）。
local function make_reader(src)
  local lines = (type(src) == "table") and src or { src }
  local li, buf, bi = 1, nil, 1
  local n = #lines
  return function()
    while true do
      if buf ~= nil and bi <= #buf then
        local b = string.byte(buf, bi)
        bi = bi + 1
        return b
      end
      if li > n then return 0 end
      local s = lines[li]
      li = li + 1
      if #s > 0 then buf, bi = decode85(s), 1 end
    end
  end
end

-- ---------------------------------------------------------------- 模型布局
-- 与生成端 Codec.layout() 一一对应；基址是 0 基，Lua 表用 +1
local function build_layout(cfg)
  local base, o = {}, 0
  local function add(name, size) base[name] = o; o = o + size end
  add("type", 4)
  add("px", 16 * cfg.pos_ctx)
  add("py", 16 * cfg.pos_ctx)
  add("w", 16 * cfg.size_ctx)
  add("h", 16 * cfg.size_ctx * cfg.h_wctx)
  add("rot", 256)
  add("g", 256)
  if cfg.color == "c0" then
    add("r", 256); add("b", 256); add("dr", 0); add("db", 0)
  elseif cfg.color == "c1" then
    add("dr", 16 * 512); add("db", 16 * 512)
  elseif cfg.color == "c1b" then
    add("dr", 32 * 512); add("db", 32 * 512)
  elseif cfg.color == "c2" then
    add("dr", 16 * 512); add("db", 16 * 4 * 512)
  else
    error("GPSS: 未知 color 模式 " .. tostring(cfg.color))
  end
  local actx = ({ none = 1, type = 3, w16 = 16, h16 = 16 })[cfg.alpha]
  if actx == nil then error("GPSS: 未知 alpha 模式 " .. tostring(cfg.alpha)) end
  add("a", actx * 256)
  return base, o
end

-- ---------------------------------------------------------------- 区间解码器

local D = {}
D.__index = D

function D:byte()
  self.pos = self.pos + 1
  return self.next()
end

local function dec_bit(d, probs, i)
  local p = probs[i]
  local bound = fl(d.range / HALF) * p
  local bit
  if d.code < bound then
    d.range = bound
    bit = 0
    probs[i] = p + fl((HALF - p) / POW2[MOVE])
  else
    d.code = d.code - bound
    d.range = d.range - bound
    bit = 1
    probs[i] = p - fl(p / POW2[MOVE])
  end
  local guard = 0
  while d.range < TOP do
    guard = guard + 1
    -- range 一旦归零就再也归一化不回来 → 死循环。宁可报错也不要卡死游戏。
    if guard > 8 or d.range <= 0 then
      error("GPSS: 码流损坏（range=" .. tostring(d.range) .. " code=" .. tostring(d.code) ..
            " pos=" .. tostring(d.pos) .. " idx=" .. tostring(i) .. "）")
    end
    d.range = d.range * 256
    d.code = (d.code * 256 + d:byte()) % MOD
  end
  return bit
end

local function dec_direct(d, nbits)
  local res = 0
  for _ = 1, nbits do
    d.range = fl(d.range / 2)
    if d.code >= d.range then
      d.code = d.code - d.range
      res = res * 2 + 1
    else
      res = res * 2
    end
    local guard = 0
    while d.range < TOP do
      guard = guard + 1
      if guard > 8 or d.range <= 0 then
        error("GPSS: 码流损坏（direct, range=" .. tostring(d.range) ..
              " pos=" .. tostring(d.pos) .. "）")
      end
      d.range = d.range * 256
      d.code = (d.code * 256 + d:byte()) % MOD
    end
  end
  return res
end

local function dec_tree(d, probs, base, nbits)
  local m = 1
  for _ = 1, nbits do
    m = m * 2 + dec_bit(d, probs, base + m + 1)
  end
  return m - POW2[nbits]
end

local function dec_uint(d, probs, base)
  local nb = dec_tree(d, probs, base, 4)
  if nb == 0 then return 0 end
  local u = POW2[nb - 1]
  if nb > 1 then u = u + dec_direct(d, nb - 1) end
  return u
end

local function unzig(u)
  if u % 2 == 0 then return u / 2 end
  return -((u + 1) / 2)
end

-- ---------------------------------------------------------------- 对外

local P = {}
P.__index = P

function Gpss.new(o)
  local cfg = {
    q_pos = o.q_pos or 0.5, q_size = o.q_size or 0.25,
    pos_ctx = o.pos_ctx or 1, size_ctx = o.size_ctx or 1, h_wctx = o.h_wctx or 1,
    color = o.color or "c1", alpha = o.alpha or "none",
    rot_mode = o.rot_mode or "canon",
  }
  local base, n = build_layout(cfg)
  local probs = {}
  for i = 1, n do probs[i] = PROB_INIT end
  local d = setmetatable({}, D)
  d.next = make_reader(o.blob)
  d.pos = 0
  d.pos = 1
  d.range = MOD - 1
  d.code = 0
  for _ = 1, 5 do
    d.code = (d.code * 256 + d:byte()) % MOD
  end
  return setmetatable({
    cfg = cfg, b = base, probs = probs, d = d,
    left = o.count or 0, st = { x = 0, y = 0, w = 0, h = 0, zx = 0, zy = 0 },
    index = 0,
  }, P)
end

function P:next()
  if self.left <= 0 then return nil end
  self.left = self.left - 1
  self.index = self.index + 1

  local cfg, b, probs, d, st = self.cfg, self.b, self.probs, self.d, self.st

  local tp = dec_tree(d, probs, b.type, 2)
  local t = TYPES[tp + 1]

  local cb = math.min(cfg.pos_ctx - 1, fl(bitlen(st.zx) / 3)) * 16
  local X = st.x + unzig(dec_uint(d, probs, b.px + cb))
  st.zx = math.abs(X - st.x)
  cb = math.min(cfg.pos_ctx - 1, fl(bitlen(st.zy) / 3)) * 16
  local Y = st.y + unzig(dec_uint(d, probs, b.py + cb))
  st.zy = math.abs(Y - st.y)

  local tc = (cfg.size_ctx == 3) and tp or 0
  local W = dec_uint(d, probs, b.w + tc * 16)
  local H, TH
  if t == "circle" then
    H, TH = W, 0
  else
    local hb = 0
    if cfg.h_wctx > 1 then hb = math.min(cfg.h_wctx - 1, fl(bitlen(W) / 3)) end
    H = dec_uint(d, probs, b.h + (tc * cfg.h_wctx + hb) * 16)
    local span = (cfg.rot_mode == "canon") and 90 or 360
    local lim = (span / 90) * 2.62 * (W * cfg.q_size)
    local nb = 8
    while nb < 13 and POW2[nb] < lim do nb = nb + 1 end
    local step = span / POW2[nb]
    local extra = nb - 8
    local hi = dec_tree(d, probs, b.rot, 8)
    local lo = dec_direct(d, extra)
    TH = (hi * POW2[extra] + lo) * step
  end

  local g = dec_tree(d, probs, b.g, 8)
  local r, bl
  if cfg.color == "c0" then
    r = dec_tree(d, probs, b.r, 8)
    bl = dec_tree(d, probs, b.b, 8)
  else
    local sh = (cfg.color == "c1" or cfg.color == "c2") and 4 or 3
    local dr = dec_tree(d, probs, b.dr + fl(g / POW2[sh]) * 512, 9)
    local ctx = fl(g / POW2[sh])
    if cfg.color == "c2" then ctx = ctx * 4 + fl(dr / 128) end
    local db = dec_tree(d, probs, b.db + ctx * 512, 9)
    r, bl = g + dr - 255, g + db - 255
  end

  local actx = 0
  if cfg.alpha == "type" then actx = tp
  elseif cfg.alpha == "w16" then actx = math.min(15, bitlen(W) * 2)
  elseif cfg.alpha == "h16" then actx = math.min(15, bitlen(H) * 2) end
  local a = dec_tree(d, probs, b.a + actx * 256, 8)

  st.x, st.y, st.w, st.h = X, Y, W, H
  return {
    t = t,
    x = X * cfg.q_pos, y = Y * cfg.q_pos,
    w = W * cfg.q_size, h = H * cfg.q_size,
    rot = TH, r = r, g = g, b = bl, a = a,
  }
end

Gpss.from85 = from85

-- 作为**独立脚本**挂到沙箱时（EXTERNAL 模式）：把解码器暴露到全局，
-- 同一个容器下的渲染脚本才拿得到它。
-- 必须写 _ENV：直接写 `Gpss = Gpss` 只是给同名的局部变量自己赋值，全局仍是 nil
--（这个坑真踩过：外置模式下渲染脚本拿到 nil，一个图元都铺不出来）。
if _ENV ~= nil then _ENV.Gpss = Gpss else _G.Gpss = Gpss end

return Gpss
