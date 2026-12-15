-- ============================================================================
-- GE-IMG Tool · Lua 渲染模板
--
-- 由 DatasetExporter 生成脚本时使用：文件里有两处占位标记，会被分别替换成配置块与数据块，
-- 其余原样输出。放在这里而不是写成 C# 字符串，是因为它本身就该是**可读、可校验的 Lua**。
-- （注意：这段注释里刻意不写出那两个标记的字面量——写了的话替换会把整块代码注进注释里，
--   生成出一份数据在注释里、跑不起来的脚本。生成器现在会在标记个数不为 1 时直接报错。）
--
-- 沙箱没有 io.*，所以数据必须内联——这就是下面那个数据块存在的理由。
-- ============================================================================

__CFG__

-- 数据源由生成器二选一注入（就是下面这两处标记）。**本节注释刻意不写出那两个标记的
-- 字面量**——写了的话替换会把数据块注进注释里，生成一份"数据在注释里、跑不起来"的脚本
-- （真发生过；生成器现在会在标记个数不为 1 时直接报错）。
--   · 紧凑包：GPSS（PACK + BLOB，base85），数据体积约为明文紧凑行的 1/4.25
--   · 明文：传统紧凑行 "t|x|y|w|h|rotDeg|rrggbbaa"
--     t: c=circle / e=ellipse / l=line
--     坐标是**源图像素**（画布换算在 decode 里做）；w/h 是外接尺寸；rotDeg 是顺时针角度
-- 两种模式的数组顺序都即绘制顺序（下标 1 在最底层）。空的那个块只是没有内容，不是语法错误。
__PACK__

local RAW = {
__RAW__
}

local pool, cursor = {}, 1
local root, preplaced, warned = nil, nil, {}
-- 分区加载：pauseFrames = 块间还要空几帧；zoneIndex = 已铺完的分区序号
local pauseFrames, zoneIndex = 0, 0

-- GPSS 包（传统模式为 nil）。解码器不在时给出可操作的报错，而不是让脚本静默铺不出图元。
local pack, packError = nil, nil
if PACK ~= nil then
  if Gpss == nil then
    packError = "数据是 GPSS 紧凑包，但找不到解码器 Gpss："
             .. "请把 geimg_pack.lua 一起映射到沙箱（见同目录 README.md）"
    printerr("[GEIMG] " .. packError)
  else
    pack = Gpss.new{
      blob = BLOB, count = PACK.count,   -- 传表而不是拼成大字符串：沙箱里整段 concat 会报 result too large
      q_pos = PACK.q_pos, q_size = PACK.q_size,
      -- flags 只用于校验：解码器认不出的组合会直接报错，不要猜
      flags = PACK.flags or 0,
    }
  end
end

local total = (pack ~= nil) and PACK.count or #RAW

-- decode / toCanvas 都在下面才定义，这里先声明，避免 nextShape 抓到同名全局
local decode, toCanvas

-- 取下一个图元（两种数据源统一入口；**两条路都必须换算到画布坐标**）
-- 注意：这里**不推进 cursor**，cursor 由 OnUpdate 统一 +1 —— 两边都加会让明文路径
-- 一次跳两个图元（真踩过：400 个只铺出 200 个）。
local function nextShape()
  if packError ~= nil then return nil end
  if pack ~= nil then
    local d = pack:next()
    if d == nil then return nil end
    return toCanvas(d)        -- GPSS 解码器吐的是源图像素，不能直接拿去 SetAnchoredPosition
  end
  if cursor > #RAW then return nil end
  return decode(RAW[cursor])  -- decode 内部已经过 toCanvas
end

local function warnOnce(key, msg)
  if warned[key] then return end
  warned[key] = true
  print("[GEIMG] " .. msg)
end

-- 逐帧回调的开/关。接口名以官方在线文档为准：**只有 `EnableUpdate`**，
-- 旧 PDF 时代流传的 `EnableTick` 在官方文档里根本不存在（"Tick" 只出现在 EnableUpdate
-- 的说明文字里）。老运行时可能还认旧名，所以两个都试一遍，都没有就告警 ——
-- 这时 OnUpdate 一帧都不会跑，图元一个都铺不出来。
local function startTick()
  if script.EnableUpdate ~= nil then
    script:EnableUpdate(true)
    return true
  elseif script.EnableTick ~= nil then
    script:EnableTick(true)
    return true
  end
  warnOnce("noStartTick", "script 上既没有 EnableUpdate 也没有 EnableTick，无法开启逐帧回调")
  return false
end

local function stopTick()
  if script.EnableUpdate ~= nil then
    script:EnableUpdate(false)
  elseif script.EnableTick ~= nil then
    script:EnableTick(false)
  else
    warnOnce("noStopTick", "script 上既没有 EnableUpdate 也没有 EnableTick，关不掉逐帧回调")
  end
end

-- 找父节点：脚本通常挂在客户端控件容器上（script.object 就是容器）；
-- 挂错了层就沿 parent 向上找同名祖先。
local function ensureRoot()
  if root ~= nil and root.alive then return true end
  local node = script.object
  if node == nil then
    warnOnce("noObject", "找不到脚本宿主对象：请把脚本挂在客户端控件容器上")
    return false
  end
  if CFG.containerName ~= "" and node.name ~= CFG.containerName then
    local p = node
    while p ~= nil and p.name ~= CFG.containerName do p = p.parent end
    if p ~= nil then node = p end
  end
  root = node
  return true
end

-- 源图像素 → UI 画布。**两种数据源都必须走这里**：GPSS 解码器吐的是源图像素，
-- 明文行也是源图像素，谁都不能跳过这一步（漏了的话图元会整体错位/镜像）。
function toCanvas(d)
  local cx = CFG.offsetX + d.x * CFG.scale
  local cy
  if CFG.flipY then
    cy = CFG.offsetY + (CFG.sourceHeight - d.y) * CFG.scale
  else
    cy = CFG.offsetY + d.y * CFG.scale
  end
  local a = d.a
  if CFG.alphaMax < 255 then a = math.floor(a * CFG.alphaMax / 255) end
  return { x = cx, y = cy, w = d.w * CFG.scale, h = d.h * CFG.scale,
           rot = d.rot, r = d.r, g = d.g, b = d.b, a = a }
end

-- 把一行明文数据解成图元（只给传统模式用）
function decode(row)
  local t, x, y, w, h, rot, hex =
    string.match(row, "^(%a+)|([^|]+)|([^|]+)|([^|]+)|([^|]+)|([^|]+)|(%x+)$")
  if t == nil then return nil end
  x, y, w, h, rot = tonumber(x), tonumber(y), tonumber(w), tonumber(h), tonumber(rot)

  local c = tonumber(hex, 16)
  local a = c % 256
  local b = math.floor(c / 256) % 256
  local g = math.floor(c / 65536) % 256
  local r = math.floor(c / 16777216) % 256

  return toCanvas{ x = x, y = y, w = w, h = h, rot = rot, r = r, g = g, b = b, a = a }
end

-- 把解出来的变换与颜色写到一个控件上
local function apply(control, d)
  control:SetAnchorMin(0.5, 0.5)
  control:SetAnchorMax(0.5, 0.5)
  control:SetPivot(0.5, 0.5)
  control:SetAnchoredPosition(d.x, d.y)
  control:SetSizeDelta(d.w, d.h)
  if d.rot ~= 0 then control:SetLocalRotation(0, 0, d.rot) end
  control:SetImage(Enum.ImageSource.StaticReference, CFG.circleAssetId)
  control.imageType = Enum.ImageType.Stretch
  control.imageColor = Color.FromRGBA(d.r, d.g, d.b, d.a)
  control:SetVisible(true)
  return control
end

-- 策略 A：运行时创建（图元数不受编辑器预摆数量限制）
local function spawnInstantiate(d, index)
  local control = game.InstantiateClientUIControl(CFG.imagePrefabId, root)
  if control == nil then
    warnOnce("instantiateFail", "实例化失败：imagePrefabId 是否填对？（见 README）")
    return nil
  end
  apply(control, d)
  -- 显式设同级索引，保证绘制顺序与数据顺序一致（painter's algorithm）
  if control.SetSiblingIndex ~= nil then control:SetSiblingIndex(index - 1) end
  return control
end

-- 策略 B：用容器里预先摆好的图片控件（无实例化开销，但要先在编辑器里摆够数量）
local function spawnPool(d, index)
  if preplaced == nil then
    preplaced = root:GetChildren() or {}
    if #preplaced < total then
      warnOnce("poolShort", "容器里只找到 " .. #preplaced .. " 个子控件，需要 " .. total
                            .. " 个：请把预摆数量调大，或把 strategy 改成 instantiate")
    end
  end
  local control = preplaced[index]
  if control == nil then return nil end
  return apply(control, d)
end

local function spawn(d, index)
  if CFG.strategy == "pool" then return spawnPool(d, index) end
  return spawnInstantiate(d, index)
end

function OnStart()
  pool, cursor, preplaced = {}, 1, nil
  pauseFrames, zoneIndex = 0, 0
  ensureRoot()
  -- 脚本的 update 开关**默认是关的**：不显式打开，OnUpdate 一帧都不会被调用，
  -- 图元铺不出来（官方文档：`script:EnableUpdate(enabled)`，false 关闭、true 重新启用）。
  if startTick() then print("[GEIMG] EnableUpdate(true) —— 已打开逐帧回调") end

  -- 图元多的时候先说清楚风险，别让它在沙箱里默默卡死
  if total > 5000 then
    printerr("[GEIMG] 警告：本数据集有 " .. total .. " 个图元（每个都是一个客户端控件），"
          .. "已按分区加载：每块 " .. tostring(CFG.zoneSize or 0) .. " 个、每帧 "
          .. tostring(CFG.budgetPerFrame or 0) .. " 个。若仍卡顿，调小这两个值。")
  end
end

function OnUpdate(dt)
  if not ensureRoot() then return end

  -- 块间喘息：这几帧什么都不铺，把主线程让给引擎做回收与渲染
  if pauseFrames > 0 then
    pauseFrames = pauseFrames - 1
    return
  end

  local budget = CFG.budgetPerFrame
  local zoneSize = CFG.zoneSize or 0
  -- 本帧最多铺到当前分区的末尾：跨区不在一帧里做，这正是"分区"的意义
  local zoneEnd = total
  if zoneSize > 0 then
    zoneEnd = math.min(cursor + zoneSize - 1, total)
  end

  while cursor <= zoneEnd and budget > 0 do
    local d = nextShape()
    if d ~= nil then
      local control = spawn(d, cursor)
      if control ~= nil then pool[#pool + 1] = control end
    end
    cursor = cursor + 1
    budget = budget - 1
  end

  -- 一块铺完：报告进度，并空出 zoneDelayFrames 帧再继续
  if zoneSize > 0 and cursor > zoneEnd and cursor <= total then
    zoneIndex = zoneIndex + 1
    pauseFrames = CFG.zoneDelayFrames or 0
    print(string.format("[GEIMG] 分区 %d 铺完：%d/%d", zoneIndex, cursor - 1, total))
  end

  if cursor > total then
    print("[GEIMG] 图元铺完：" .. #pool .. "/" .. total)
    stopTick()   -- 铺完就关掉逐帧回调，避免常驻开销
  end
end

function OnDestroy()
  if pool ~= nil then
    for i = 1, #pool do
      if pool[i] ~= nil and pool[i].alive then game.DestroyClientUIControl(pool[i]) end
    end
  end
  pool, root, preplaced = nil, nil, nil
end
