# LiteMonitor++ 插件开发完全指南 (v1.0)

> 本插件系统最初由上游项目 LiteMonitor 设计（原作者 Diorser，MIT 协议），
> 本项目沿用其插件规范并继续维护。插件规范本身向后兼容上游。

欢迎使用 LiteMonitor++ 插件系统！

本指南专为初学者设计，旨在帮助你从零开始编写自己的监控插件。无需精通编程，只需了解基本的 JSON 格式即可上手。

---

## 目录

1.  [什么是插件？](#1-什么是插件)
2.  [快速开始：你的第一个插件](#2-快速开始你的第一个插件)
3.  [核心概念：数据是如何流动的？](#3-核心概念数据是如何流动的)
4.  [详细配置手册](#4-详细配置手册)
    *   [4.1 Meta (基本信息)](#41-meta-基本信息)
    *   [4.2 Inputs (让用户配置)](#42-inputs-让用户配置)
    *   [4.3 Execution (获取数据)](#43-execution-获取数据)
    *   [4.3.1 步骤级兜底：continue_on_error 与 native:// 本地处理器](#431-步骤级兜底continue_on_error-与-native-本地处理器)
    *   [4.4 Extract (提取数据)](#44-extract-提取数据)
    *   [4.5 Process (加工数据)](#45-process-加工数据)
    *   [4.6 Outputs (显示结果)](#46-outputs-显示结果)
5.  [实战案例库](#5-实战案例库)
6.  [常见问题 (FAQ)](#6-常见问题-faq)

---

## 1. 什么是插件？

LiteMonitor++ 的插件是一个 **`.json` 文本文件**，存放在 `resources/plugins/` 目录下。
它告诉程序：
1.  **去哪里拿数据？** (例如：访问天气 API)
2.  **怎么处理数据？** (例如：把温度从华氏度转为摄氏度)
3.  **怎么显示数据？** (例如：在任务栏显示 "上海 25°C")

### 命名规范（重要）

*   **文件名必须等于 `id` + `.json`** —— 例如 `id: "hello_world"` 对应文件 `hello_world.json`。
    这是插件市场判定"这个插件是不是我装的"的唯一依据，名字对不上会导致插件无法被市场管理与卸载。
*   `id` 只能包含 `A-Za-z0-9_-`，最长 64 字符。
*   `id` 一经发布即**不可更改** —— 它是用户的安装主键，改 id 等于换插件。
*   `id` 不能与内置插件重名。内置 id 清单：`Bilibili`、`Crypto`、`Exchange`、`GitHub`、`Hitokoto`、
    `Holiday`、`ProxyLatency`、`PublicIP`、`Stock`、`UniversalAPI`、`Weather`、`WeiboHot`。
*   `meta.author` 请填真实作者（GitHub 用户名最佳），不要用 `User` / `YourName` 这类占位符。

---

## 2. 快速开始：你的第一个插件

让我们编写一个最简单的插件：**显示一段固定的文字**。

**步骤：**
1.  在 `resources/plugins/` 下新建文件 `hello_world.json`（文件名 = `id` + `.json`）。
2.  复制以下内容并保存：

```json
{
  "id": "hello_world",
  "meta": {
    "name": "你好世界",
    "version": "1.0",
    "author": "Me",
    "description": "我的第一个插件"
  },
  "execution": {
    "type": "chain",
    "interval": 60,  // 每 60 秒刷新一次
    "steps": []      // 这里为空，表示不需要联网
  },
  "outputs": [
    {
      "key": "msg",
      "label": "演示",
      "format_val": "Hello World!",
      "unit": ""
    }
  ]
}
```
3.  重启 LiteMonitor++ 或在设置页面点击“重载插件”。
4.  在插件设置页，你应该能看到“你好世界”插件，添加它，你的任务栏就会显示 "Hello World!"。

---

## 3. 核心概念：数据是如何流动的？

理解 **Context (上下文/变量池)** 是开发插件的关键。你可以把它想象成一个“购物篮”。

1.  **Inputs (进货)**: 用户在设置界面填写的配置（如城市名 `city`），首先被放入篮子。
    *   篮子：`{ "city": "Beijing" }`
2.  **Execution & Extract (采摘)**: 插件上网请求 API，提取出温度 `temp`，放入篮子。
    *   篮子：`{ "city": "Beijing", "temp": "25" }`
3.  **Process (加工)**: 插件发现温度是纯数字，想加个符号，于是生成新变量 `temp_display`。
    *   篮子：`{ "city": "Beijing", "temp": "25", "temp_display": "25°C" }`
4.  **Outputs (上架)**: 最后，插件从篮子里拿出 `temp_display` 显示在屏幕上。

---

## 4. 详细配置手册

### 4.1 Meta (基本信息)
描述插件是干什么的。

```json
"meta": {
  "name": "天气监控",      // 插件名 (显示在添加列表)
  "name_en": "Weather Monitor", // 英文名 (界面为非中文时优先使用)
  "version": "1.0",       // 版本号
  "author": "你的名字",    // 作者
  "description": "从 WeatherAPI 获取实时天气", // 详细描述
  "description_en": "Real-time weather from WeatherAPI" // 英文描述
}
```

**关于 `_en` 后缀的双语字段**：

程序界面支持多语言。下列字段都提供了中文与英文两份，程序按当前界面语言自动选择：

| 字段 | 中文 | 英文 | 缺失时的行为 |
|---|---|---|---|
| `meta.name` | `name` | `name_en` | 英文缺失时回退中文 |
| `meta.description` | `description` | `description_en` | 英文缺失时回退中文 |
| `inputs[].label` | `label` | `label_en` | 英文缺失时回退中文 |
| `outputs[].label` | `label` | `label_en` | 英文缺失时回退中文 |
| `outputs[].short_label` | `short_label` | `short_label_en` | 英文缺失时回退中文 |

*   简体中文与繁体中文界面一律使用中文字段（`_en` 不会被使用）。
*   英文缺失**不会**显示空白，而是回退中文 —— 但仍建议补全，让非中文用户看到原生文案。
*   `short_label` 为 `" "`（单个空格）表示"隐藏这个标签"，此语义在英文下同样保留 —
    此时的 `short_label_en` 也应填 `" "`，不要填真实文案。

### 4.2 Inputs (让用户配置)
定义设置界面，让用户输入参数。

```json
"inputs": [
  {
    "key": "city",            // 变量名 (在后面用 {{city}} 引用)
    "label": "城市名称",       // 设置界面显示的标题
    "label_en": "City",       // 英文标题 (界面为非中文时使用)
    "type": "text",           // 输入框类型: text (文本), select (下拉框)
    "default": "Shanghai",    // 默认值
    "placeholder": "请输入拼音", // 提示语
    "scope": "target"         // 作用域 (见下文)
  }
]
```

**关于 Scope (作用域):**
*   `"target"` (**推荐**): 每个监控项独立配置。例如：你可以添加两个监控项，一个看“北京”天气，一个看“上海”天气。
*   `"global"`: 全局共享。例如：API Key，通常所有监控项都用同一个 Key，填一次就行了。

### 4.3 Execution (获取数据)
定义如何联网获取数据。

**1. `api_json` (简单请求)**
最常用的模式，请求一个 URL 并解析 JSON。

```json
"execution": {
  "type": "api_json",
  "url": "https://api.weather.com/v1/current",
  "method": "GET"
}
```

**2. `chain` (链式请求 / 高级模式)**
支持分步执行，适合复杂场景（如需要代理、需要先获取Token、或多次请求）。

```json
"execution": {
  "type": "chain",
  "interval": 60,
  "steps": [
    {
      "id": "step1",
      "url": "https://google.com",
      "proxy": "{{proxy_server}}", // (可选) 支持代理，如 "127.0.0.1:7890"
      "cache_minutes": 0            // (可选) 缓存时间
    }
  ]
}
```

### 4.3.1 步骤级兜底：`continue_on_error` 与 `native://` 本地处理器

链式执行里，每个 `step` 除了 `url` / `extract` 之外，还有两个与**失败处理**直接相关的字段。

**1. `continue_on_error`（默认 `false`）—— 允许本步骤失败后继续下一步**

默认行为：任何一个步骤失败，整条链立即中断，界面显示错误状态。

把 `continue_on_error` 置为 `true` 后，该步骤的**业务可恢复失败**会被吞掉，执行链继续往下走：

| 失败类型 | 是否可恢复（可继续下一步） |
| :--- | :--- |
| 请求失败（网络故障、非 2xx 状态码） | 可恢复 |
| 单请求超时 | 可恢复 |
| 响应体不是合法 JSON | 可恢复 |
| 字段提取失败（空值或错误占位） | 可恢复 |
| 外层取消（插件被卸载 / 程序退出） | 不可恢复，必须中断 |
| 单次执行总时长耗尽 | 不可恢复，必须中断 |
| 沙箱违规（并发数、响应体大小、步数、目标数、凭据目标、重定向） | 不可恢复，必须中断 |

> **注意：未列入上表的异常一律不可恢复**：兜底只吞"业务上确实可以换一个数据源"的失败，
> 不会把未知错误降级成一个看起来正常的值。

**关键语义：失败步骤不会留下半成品。**
`continue_on_error` 的步骤在**临时上下文**里执行，只有成功才把提取到的变量合并回链上下文。
因此失败步骤留下的占位错误值不会污染后续步骤，也不会让后续步骤的 `skip_if_set` 误判为"已经有值了"。

**2. `skip_if_set` —— 有值就跳过这一步**

`skip_if_set` 读的是**链上下文**里的变量：非空就跳过这一步。
把它和 `continue_on_error` 配对使用，就得到标准的"主源 → 备用源"模板：

```json
"steps": [
  {
    "id": "fetch_holiday",
    "url": "https://timor.tech/api/holiday/next",
    "response_format": "json",
    // 主源失败也要继续往下走
    "continue_on_error": true,
    "extract": { "name": "holiday.name", "rest": "holiday.rest" }
  },
  {
    "id": "fallback_newyear",
    "url": "native://newyear",
    // 主源成功（rest 已有值）时跳过本地兜底
    "skip_if_set": "rest",
    "extract": { "name": "name", "date": "date", "rest": "rest" }
  }
]
```

主源成功 → `rest` 有值 → 兜底步骤被跳过；主源失败 → `rest` 没有值 → 执行兜底步骤。
主源恢复后，下一次执行会自动回到主源，无需用户干预。

**3. `native://` 本地处理器**

`native://` 开头的 URL 走**本地处理器**，不触网。当前可用：

| 处理器 | 作用 | 返回的 JSON |
| :--- | :--- | :--- |
| `native://newyear` | 按**本机日期**计算"距离元旦还有多少天" | `{"name":"元旦","date":"2027-01-01","rest":1,"source":"local"}` |
| `native://citycode` | 城市编码查询（见案例 2） | — |
| `native://crypto` | 加密货币行情 | — |

> **注意**：`native://newyear` **只算元旦这一天的日期差**，不推测调休安排、也不产出"下一个法定节假日"。
> 它的 `name` 恒为"元旦"、`source` 恒为 `"local"`，界面据此可与主源的节假日名区分开 ——
> **不要把它当成法定节假日 / 调休数据展示**。

### 4.4 Extract (提取数据)
从 API 返回的 JSON 结果中抓取你想要的数据。

假设 API 返回：
```json
{
  "location": { "name": "Beijing" },
  "data": {
    "current": { "temp_c": 25.5 },
    "forecast": [ { "day": "Mon" }, { "day": "Tue" } ]
  },
  "rates": { "CNY": 7.2 }
}
```

**提取规则写法：**

| 目标变量 | JSON 路径写法 | 说明 |
| :--- | :--- | :--- |
| `"city_name"` | `"location.name"` | 提取对象属性 |
| `"temperature"`| `"data.current.temp_c"`| 多层嵌套 |
| `"tomorrow"` | `"data.forecast[1].day"`| 数组索引 (从0开始) |
| `"my_rate"` | `"rates.{{currency}}"` | **动态提取** (v1.1新功能): 如果变量 `currency` 是 "CNY"，则提取 `rates.CNY` |
| `"raw_html"` | `"$"` | **全文提取**: 仅当 response_format 为 text 时，提取整个响应内容 |

```json
"extract": {
  "temp": "data.current.temp_c",
  "city_name": "location.name"
}
```

### 4.5 Process (加工数据)
数据提取出来后，可能不满足显示需求（例如需要截取字符串、判断颜色），这时就需要 Process。

它是一个**有序列表**，按顺序执行。

#### 常用功能函数：

**1. `regex_replace` (正则替换)**
*   用途：去掉多余字符，或提取特定部分。
*   支持模版：`to` 字段，支持使用 `{{variable}}` 引用变量。
*   示例：把 "25.555" 变成 "25.5"
```json
{
  "var": "temp_fixed",       // 结果存到这个新变量
  "source": "temp",          // 源变量
  "function": "regex_replace",
  "pattern": "(\\d+\\.\\d).*", // 正则表达式
  "to": "$1"                 // 替换内容
}
```

**2. `regex_match` (正则匹配)**
*   用途：从文本中提取匹配的内容（通常用于 `response_format: "text"`）。
*   示例：从 HTML 中提取 IP 地址。
```json
{
  "var": "ip",
  "source": "raw_html",
  "function": "regex_match",
  "pattern": "Current IP Address: (\\d+\\.\\d+\\.\\d+\\.\\d+)",
  "to": "1" // 提取第1个捕获组
}
```

**3. `threshold_switch` (阈值开关：数值范围 -> 字符串 映射器)**
*   用途：根据数值大小，映射为不同的字符串值，常用于根据数值改变颜色。
*   **颜色代码**：`"0"`=绿色(安全), `"1"`=黄色(警告), `"2"`=红色(危险)。
```json
{
  "var": "color_state",
  "source": "cpu_usage",
  "function": "threshold_switch",
  "value_map": {
    "0": "0",   // 大于等于 0 -> 绿色
    "80": "1",  // 大于等于 80 -> 黄色
    "90": "2"   // 大于等于 90 -> 红色
  }
}
```

**4. `map` (字典映射)**
*   用途：把代码转为人类可读的文字。
*   示例：把 "rainy" 转为 "下雨"
```json
{
  "var": "weather_icon",
  "source": "condition",
  "function": "map",
  "map": {
    "sunny": "晴",
    "cloudy": "阴",
    "rainy": "雨"
  }
}
```

**5. `resolve_template` (组合字符串)**
*   用途：把多个变量拼在一起。
*   示例：把 "25" 和 "C" 拼成 "25°C"
```json
{
  "var": "full_text",
  "source": "temp", // source 只要不为空即可，实际内容看 template
  "function": "resolve_template",
  // 实际上你可以在 outputs 里直接拼，这里仅用于复杂逻辑
}
```

### 4.6 Outputs (显示结果)
最后一步，告诉 LiteMonitor++ 在任务栏显示什么。

```json
"outputs": [
  {
    "key": "main",
    "label": "{{city_name}}", // 标签：显示在数值左边 (如 "北京:")
    "label_en": "{{city_name}}", // 英文标签 (界面为非中文时使用)
    "short_label": "W",       // 短标签：空间不足时显示
    "short_label_en": "W",    // 英文短标签
    "format_val": "{{temp}}", // 数值部分
    "unit": "°C",             // 单位后缀
    "color": "{{color_state}}",// 绑定颜色变量
    "viz": "bar",             // (可选) 声明式可视化样式: auto / text / bar / ring / sparkline / badge
    "value": "{{temp}}",      // (可选) 用于进度、阈值或曲线采样的原始数值模板
    "ratio": "",              // (可选) 显式归一化比例模板 (支持 0..1 或 0..100)
    "min": -10,               // (可选) 归一化下限，与 max 配合把 value 映射到 0..1
    "max": 45,                // (可选) 归一化上限
    "sparkline": true,        // (可选) 是否记录历史数值供主面板/任务栏绘制迷你趋势波形
    "thresholds": {           // (可选) 数值自动三色阈值 (未指定 color 时生效)
      "warn": 30,
      "crit": 38,
      "invert": false         // true 表示数值越低越告警 (如剩余电量/余额)
    }
  }
]
```

**声明式可视化字段说明（全部可选，省略时保持纯文本模式并完全向后兼容）**：
*   `viz`: 决定在 GPU 主面板与 Bento 卡片中的呈现形态，支持 `auto`（自动）、`text`（纯文本）、`bar`（线性进度条）、`ring`（300° 圆环仪表）、`sparkline`（迷你趋势波形）、`badge`（状态徽章）。
*   `value` / `ratio` / `min` / `max`: 提供可归一化的数值源；填写 `ratio` 时优先消费，否则用 `(value - min) / (max - min)` 计算填充比例，同时驱动 `sparkline` 采样与 `thresholds` 自动变色。
*   `sparkline`: 设为 `true` 后，每次刷新会将解析出的数值写入短时趋势缓冲，支持主面板迷你曲线、单击 90 秒内联展开以及 Win11 任务栏 `MiniSparkline` 样式。
*   `thresholds`: 声明 `warn` / `crit`（及可选 `invert: true`），无需手写 `process` 规则即可自动切换正常/警告/危急颜色。

**小技巧：高级模版语法**

LiteMonitor++ 支持更丰富的模版逻辑，让你的插件更智能。

**1. Fallback (兜底) 语法 `??`**
如果变量为空，则使用备用值。支持多级回退和字符串常量。
*   `{{city_name ?? city ?? 'Loading...'}}`
    *   含义：优先用 API 返回的 `city_name`；如果没有，用用户输入的 `city`；如果还没输入，显示文本 "Loading..."。
*   `{{target_url ?? 'http://default.com'}}`

**2. Ternary (三元运算) 语法 `? :`**
根据条件显示不同内容。
*   `{{is_running ? 'Running' : 'Stopped'}}`
    *   含义：如果变量 `is_running` 存在且不为空，显示 "Running"，否则显示 "Stopped"。
*   `{{proxy ? proxy_ip : 'Direct'}}`
    *   含义：如果变量 `proxy` 有值，显示 `proxy_ip` 的值；否则显示 "Direct"。
    *   注意：支持返回字符串常量（带引号）或变量值（不带引号）。

**3. 内置变量**
系统会在执行过程中自动注入一些特殊变量：
*   `__latency__`: 请求往返耗时 (ms)。可用于显示延迟或根据延迟改变颜色。

**注意**：字符串常量建议使用单引号 `'` 包裹。

---

## 5. 实战案例库

### 案例 1: 简单的 IP 查询 (标准 JSON)
这是一个不需要用户输入的简单插件。

```json
{
  "id": "public_ip",
  "meta": { "name": "公网IP", "version": "1.0", "author": "Demo" },
  "execution": {
    "type": "chain", "interval": 300,
    "steps": [
      {
        "id": "get_ip",
        "url": "https://api.ipify.org?format=json",
        "extract": { "ip": "ip" }
      }
    ]
  },
  "outputs": [
    { "key": "ip", "label": "IP", "format_val": "{{ip}}" }
  ]
}
```

### 案例 2: 自动定位天气 (链式请求 + 缓存 + 条件跳过)
这个案例展示了真正的**链式请求**能力。
逻辑：先尝试自动获取 IP 所在的城市；如果用户手动填了城市，则跳过自动定位步骤，直接查询天气。

```json
{
  "id": "auto_weather",
  "meta": { "name": "自动天气", "version": "1.0", "author": "Demo" },
  "inputs": [
    // 允许用户手动覆盖城市
    { "key": "manual_city", "label": "手动城市(可选)", "type": "text", "placeholder": "留空则自动定位" }
  ],
  "execution": {
    "type": "chain", "interval": 600,
    "steps": [
      {
        "id": "locate",
        "url": "http://ip-api.com/json",
        // 关键点 1: 条件跳过
        // 如果用户填了 manual_city，就不跑这一步了，省一次请求
        "skip_if_set": "manual_city",
        // 关键点 2: 缓存
        // IP 定位结果很久才变，缓存 60 分钟，避免频繁请求
        "cache_minutes": 60,
        "extract": { "city": "city" }
      },
      {
        "id": "weather",
        // 关键点 3: 变量回退
        // 优先用 manual_city，没有则用上一步获取的 city
        "url": "https://wttr.in/{{manual_city ?? city}}?format=j1",
        "extract": { 
          "temp": "current_condition[0].temp_C",
          "desc": "current_condition[0].lang_zh[0].value"
        }
      }
    ]
  },
  "outputs": [
    { 
      "key": "main", 
      "label": "{{manual_city ?? city}}", 
      "format_val": "{{temp}}°C {{desc}}" 
    }
  ]
}
```

### 案例 3: 汇率监控 (进阶 - 动态 Key)
展示如何根据用户输入提取不同的 JSON 字段。

```json
{
  "id": "exchange_rate",
  "meta": { "name": "汇率", "version": "1.0", "author": "Demo" },
  "inputs": [
    { "key": "target", "label": "目标货币", "default": "CNY", "scope": "target" }
  ],
  "execution": {
    "type": "chain", "interval": 60,
    "steps": [
      {
        "id": "fetch",
        "url": "https://api.frankfurter.app/latest?to={{target}}",
        "extract": {
          // 关键点：这里用了 {{target}} 动态提取
          // 如果用户填 CNY，就提取 rates.CNY
          "rate": "rates.{{target}}" 
        }
      }
    ]
  },
  "outputs": [
    { "key": "rate", "label": "EUR/{{target}}", "format_val": "{{rate}}" }
  ]
}
```

---

## 6. 常见问题 (FAQ)

**Q: 为什么显示 "[ERROR]" (Error)?**
A: 通常是网络请求失败。请检查 URL 是否正确，或者 API 是否需要翻墙。

**Q: 为什么显示 "[UNKNOWN]" (Unknown)?**
A: JSON 解析失败。说明你 `extract` 里的路径写错了，或者 API 返回的结构变了。

**Q: 为什么显示 "[EMPTY]" (Empty)**
A: 变量提取成功了，但是那个字段的值是空的。

**Q: 修改了 json 没生效？**
A: 需要在 LiteMonitor++ 的插件设置页面操作关闭->保存>启动，或者直接重启软件。

**Q: 怎么调试？**
A: 可以在 `outputs` 里临时加一项，把 `format_val` 设为整个 JSON (`"{{$raw}}"`) 或者中间变量，看看数据到底是什么。
