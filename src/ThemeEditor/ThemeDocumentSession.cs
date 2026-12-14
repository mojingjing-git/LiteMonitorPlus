using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.src.Core;

namespace LiteMonitor.ThemeEditor
{
    /// <summary>保存结果：分别报告验证、写盘与冲突（重做计划 §5.2）。</summary>
    public sealed record ThemeSaveResult
    {
        public bool Success { get; init; }
        public bool ExternalConflict { get; init; }
        public string? Error { get; init; }
        public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();
        public string? WrittenSha256 { get; init; }

        public static ThemeSaveResult Ok(string sha256, IReadOnlyList<string> diagnostics) =>
            new() { Success = true, WrittenSha256 = sha256, Diagnostics = diagnostics };

        public static ThemeSaveResult Fail(string error, bool externalConflict = false) =>
            new() { Success = false, Error = error, ExternalConflict = externalConflict };
    }

    /// <summary>一次字段编辑：JSON 补丁值 + 对草稿对象的就地应用。</summary>
    /// <param name="JsonPath">主题 JSON 路径（点分、规范大小写，如 <c>color.background</c>）。</param>
    /// <param name="JsonValue">写入值；null 表示删除该键（按描述器"恢复缺省"语义）。</param>
    /// <param name="ApplyDraft">把值应用到草稿 Theme 的委托（属性目录提供）；null = 仅补丁不落草稿。</param>
    public sealed record ThemeFieldEdit(string JsonPath, JsonNode? JsonValue, Action<Theme>? ApplyDraft);

    /// <summary>
    /// 独立编辑会话（重做计划 §5.1）：只持有配置，不持有主窗口 Theme、Font、GPU 或采集器。
    ///
    /// ★ 补丁式保存（"缺省不被物化"）：
    ///   会话保留**源 JSON 字节**与**覆盖层**（路径 → 值/删除）两张信息：
    ///   - 打开未编辑时保存，写回与源文件逐字节相同的内容；
    ///   - 编辑后保存 = 源 JSON 上就地替换被编辑的键（大小写不敏感定位、保留原键名大小写），
    ///     未触碰的字段（含全部未知扩展键）原样保留，**不**全量序列化带默认值的 Theme；
    ///   - "恢复缺省"= 覆盖层删除该键，写回后该键从 JSON 消失，由模型缺省接管。
    ///   最终载荷重新通过现有解析与校验，再交给 <see cref="ThemeFileService"/> 的共用原子写入核心。
    /// </summary>
    public sealed class ThemeDocumentSession : IDisposable
    {
        private bool _disposed;

        /// <summary>
        /// 释放草稿持有的 GDI 字体（每次打开文档建一组，漏掉就只能等终结器）。
        /// <para>
        /// ★ 草稿字体被预览控件**借用**（预览不持有所有权，见 <c>ThemePreviewControl</c> 的类型注释），
        /// 因此只能在预览已经切到别的草稿之后调用；在预览仍引用本会话时释放，
        /// 下一次绘制会命中已释放的 <see cref="Font"/> 并抛 GDI+ 异常。
        /// </para>
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Draft.DisposeFonts();
        }

        private readonly ThemeDocumentHistory _history = new();
        private byte[] _sourceBytes;
        private JsonObject _sourceJson;
        private ThresholdConfig? _sourceThresholds;
        private readonly Dictionary<string, JsonNode?> _overlay = new(StringComparer.Ordinal);

        /// <summary>主题名（同目录唯一文档身份）。</summary>
        public string ThemeName { get; private set; }

        /// <summary>源文件完整路径。</summary>
        public string SourcePath { get; private set; }

        /// <summary>最近一次加载／保存的文件 SHA-256（十六进制小写）。</summary>
        public string SourceSha256 { get; private set; }

        /// <summary>草稿配置（预览与检查器直接读取；运行中主题不受影响）。</summary>
        public Theme Draft { get; private set; }

        /// <summary>文档修订号：每次提交编辑 +1；保存基线另记。</summary>
        public long Revision { get; private set; } = 1;

        /// <summary>已保存基线对应的修订号。</summary>
        public long SavedRevision { get; private set; } = 1;

        /// <summary>是否存在未保存修改。</summary>
        public bool IsDirty => Revision != SavedRevision;

        /// <summary>撤销／重做状态。</summary>
        public int UndoCount => _history.UndoCount;
        public int RedoCount => _history.RedoCount;

        /// <summary>恢复副本标记：源文件摘要冲突时打开的副本，保存前必须另存为新名。</summary>
        public bool IsRecoveredCopy { get; internal set; }

        private ThemeDocumentSession(string themeName, string sourcePath, byte[] sourceBytes)
        {
            ThemeName = themeName;
            SourcePath = sourcePath;
            _sourceBytes = sourceBytes;
            SourceSha256 = Sha256Of(sourceBytes);
            _sourceJson = ParseRoot(sourceBytes);
            GateRenderingBlock(_sourceJson);

            Draft = ParseDraft(sourceBytes);
            _sourceThresholds = Draft.Thresholds is not null
                ? AppearanceThemeConfig.CloneThresholds(Draft.Thresholds)
                : new ThresholdConfig();
        }

        /// <summary>
        /// GPU 主题准入闸：必须存在 <c>rendering</c> 块且 <c>backend == "gpu"</c>；
        /// 非 GPU 主题（缺少 rendering 块或 backend 非 gpu）拒绝打开，原始数据不改动。
        /// </summary>
        private static void GateRenderingBlock(JsonObject root)
        {
            if (!ThemeKindClassifier.TryGetProperty(root, "rendering", out JsonNode? renderingNode) ||
                renderingNode is not JsonObject rendering)
            {
                throw new InvalidDataException(
                    "仅支持 GPU 主题（缺少 rendering 配置段）。");
            }

            string? backend = ThemeKindClassifier.TryGetProperty(rendering, "backend", out JsonNode? backendNode) &&
                backendNode is JsonValue value &&
                value.GetValueKind() == JsonValueKind.String &&
                value.TryGetValue<string>(out string? raw)
                ? raw?.Trim()
                : null;

            if (!string.Equals(backend, ThemeRenderingConfig.GpuBackend, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "仅支持 GPU 主题（rendering.backend 必须为 gpu）。");
            }
        }


        // ------------------------------------------------------------
        // 打开
        // ------------------------------------------------------------

        /// <summary>从主题目录打开既有主题。</summary>
        public static ThemeDocumentSession Open(string themeName)
        {
            ThemeDocument document = ThemeDocumentStore.Read(themeName);
            return new ThemeDocumentSession(document.ThemeName, document.SourcePath, document.SourceBytes);
        }

        /// <summary>从字节打开（测试与恢复路径）。</summary>
        internal static ThemeDocumentSession FromSourceBytes(string themeName, string sourcePath, byte[] sourceBytes)
        {
            return new ThemeDocumentSession(themeName, sourcePath, sourceBytes);
        }

        private static JsonObject ParseRoot(byte[] bytes)
        {
            JsonNode? root = JsonNode.Parse(
                bytes,
                nodeOptions: null,
                documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true });
            return root as JsonObject
                ?? throw new InvalidDataException("Theme JSON root must be an object.");
        }

        private static Theme ParseDraft(byte[] bytes)
        {
            string json = System.Text.Encoding.UTF8.GetString(bytes);
            Theme? theme = JsonSerializer.Deserialize<Theme>(json, ThemeManager.CreateSerializerOptions())
                ?? throw new InvalidDataException("Theme JSON parse failed.");
            ThemeManager.PruneExtensionDataConflicts(theme);
            theme.BuildFonts();
            return theme;
        }

        /// <summary>
        /// 只解析配置图、**不构建运行期字体**：用于"仅取 thresholds"与"校验载荷"这类
        /// 不需要 GDI 字体句柄的场景。
        /// <para>
        /// ★ 这些调用点此前一律走 <see cref="ParseDraft"/>，凭空多出 4 个 Font 且从不释放
        /// ——每次撤销/重做、每次保存都泄漏一组 GDI 字体句柄（只等终结器回收）。
        /// </para>
        /// </summary>
        private static Theme ParseConfigOnly(byte[] bytes)
        {
            string json = System.Text.Encoding.UTF8.GetString(bytes);
            Theme? theme = JsonSerializer.Deserialize<Theme>(json, ThemeManager.CreateSerializerOptions())
                ?? throw new InvalidDataException("Theme JSON parse failed.");
            ThemeManager.PruneExtensionDataConflicts(theme);
            return theme;
        }

        // ------------------------------------------------------------
        // 编辑（含撤销／重做）
        // ------------------------------------------------------------

        /// <summary>
        /// 应用一次字段编辑：写覆盖层、改草稿、提交事务。
        /// 同一 <paramref name="coalesceKey"/> 在合并窗口内的连续调用并入同一可撤销事务。
        /// </summary>
        /// <param name="coalesceKey">合并键（通常是 <paramref name="edit"/>.JsonPath）。</param>
        public void ApplyEdit(ThemeFieldEdit edit, string? coalesceKey = null)
        {
            ArgumentNullException.ThrowIfNull(edit);
            string key = coalesceKey ?? edit.JsonPath;

            ThemeEditTransaction txn = _history.BeginOrMerge(key, Draft);
            JsonNode? overlayBefore = GetEffectiveValue(edit.JsonPath);

            edit.ApplyDraft?.Invoke(Draft);

            _overlay[edit.JsonPath] = edit.JsonValue is null ? null : edit.JsonValue.DeepClone();
            _history.RecordEdit(txn, Draft, new ThemeOverlayChange(edit.JsonPath, overlayBefore, edit.JsonValue?.DeepClone()));
            Revision++;
        }

        /// <summary>
        /// 按属性描述符提交一次编辑：主编辑（ToJson/Setter）加描述符声明的副作用编辑
        /// 共用一个撤销事务（coalesceKey = 主编辑 JsonPath）。副作用快照在主编辑之后
        /// 读取——主编辑只写自己的路径，不影响副作用路径的有效值。
        /// </summary>
        public void ApplyPropertyEdit(ThemePropertyDescriptor property, object? value)
        {
            ArgumentNullException.ThrowIfNull(property);
            ApplyPropertyCore(property, property.ToJson(value), theme => property.Setter(theme, value), value);
        }

        /// <summary>
        /// "恢复默认"：主编辑以删除覆盖（JsonValue=null）提交、草稿回写模型缺省，
        /// 副作用按缺省值计算——与解析器"删键由模型缺省接管"的语义一致。
        /// 使用独立撤销事务（<c>$reset:</c> 前缀键）：恢复默认是用户明确的独立操作，
        /// 撤销时只回退这一步，不与同路径的常规编辑合并。
        /// </summary>
        public void ApplyPropertyReset(ThemePropertyDescriptor property)
        {
            ArgumentNullException.ThrowIfNull(property);
            object? modelDefault = property.DefaultGetter();
            ApplyPropertyCore(property, null, theme => property.Setter(theme, modelDefault), modelDefault,
                transactionKey: "$reset:" + property.JsonPath);
        }

        private void ApplyPropertyCore(
            ThemePropertyDescriptor property,
            JsonNode? json,
            Action<Theme> applyDraft,
            object? sideEffectValue,
            string? transactionKey = null)
        {
            // 主编辑与副作用编辑必须同键，否则会被拆进两个撤销事务。
            string key = transactionKey ?? property.JsonPath;
            ApplyEdit(new ThemeFieldEdit(property.JsonPath, json, applyDraft), coalesceKey: key);

            IReadOnlyList<ThemeFieldEdit>? sideEffects = property.SideEffects?.Invoke(this, sideEffectValue);
            if (sideEffects is null) return;

            foreach (ThemeFieldEdit edit in sideEffects)
            {
                ApplyEdit(edit, coalesceKey: key);
            }
        }

        /// <summary>撤销最近一个事务；无可撤销时返回 false。</summary>
        public bool Undo()
        {
            ThemeEditTransaction? txn = _history.PopUndo();
            if (txn is null) return false;

            bool fontsChanged = FontsDiffer(Draft.Font, txn.BeforeSnapshot.Font);
            AppearanceThemeConfig.RestoreConfig(Draft, txn.BeforeSnapshot);
            if (fontsChanged)
            {
                Draft.DisposeFonts();
                Draft.BuildFonts();
            }
            ApplyOverlayChanges(txn.Changes, useAfter: false);
            NormalizeThresholdsToSource();
            Revision++;
            return true;
        }

        /// <summary>重做最近被撤销的事务；无可重做时返回 false。</summary>
        public bool Redo()
        {
            ThemeEditTransaction? txn = _history.PopRedo();
            if (txn is null) return false;

            bool fontsChanged = FontsDiffer(Draft.Font, txn.AfterSnapshot.Font);
            AppearanceThemeConfig.RestoreConfig(Draft, txn.AfterSnapshot);
            if (fontsChanged)
            {
                Draft.DisposeFonts();
                Draft.BuildFonts();
            }
            ApplyOverlayChanges(txn.Changes, useAfter: true);
            NormalizeThresholdsToSource();
            Revision++;
            return true;
        }

        private static bool FontsDiffer(FontConfig? a, FontConfig? b)
        {
            if (ReferenceEquals(a, b)) return false;
            if (a is null || b is null) return true;
            return !string.Equals(a.Family, b.Family, StringComparison.Ordinal) ||
                   !string.Equals(a.ValueFamily, b.ValueFamily, StringComparison.Ordinal) ||
                   Math.Abs(a.Title - b.Title) > 0.001f ||
                   Math.Abs(a.Group - b.Group) > 0.001f ||
                   Math.Abs(a.Item - b.Item) > 0.001f ||
                   Math.Abs(a.Value - b.Value) > 0.001f ||
                   a.Bold != b.Bold;
        }

        // ------------------------------------------------------------
        // [S05] 阈值覆盖清理（状态阈值来自生效设置；主题只负责颜色）
        // ------------------------------------------------------------

        /// <summary>路径是否指向 thresholds 块（根段大小写不敏感；含子树/叶字段/删除标记）。</summary>
        private static bool IsThresholdsPath(string jsonPath)
        {
            int dot = jsonPath.IndexOf('.');
            string root = dot < 0 ? jsonPath : jsonPath[..dot];
            return root.Equals("thresholds", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 草稿 thresholds 恢复为源文档值：源文件已有阈值原样生效；
        /// 源文档没有 thresholds 块时保持模型缺省实例（不合成）。
        /// 撤销／重做的配置快照里可能烘着清理前的旧阈值，恢复后必须重申。
        /// </summary>
        private void NormalizeThresholdsToSource()
        {
            try
            {
                if (_sourceThresholds is not null)
                {
                    Draft.Thresholds = AppearanceThemeConfig.CloneThresholds(_sourceThresholds);
                    return;
                }

                var parsedThresholds = ParseConfigOnly(_sourceBytes).Thresholds;
                _sourceThresholds = parsedThresholds is not null
                    ? AppearanceThemeConfig.CloneThresholds(parsedThresholds)
                    : new ThresholdConfig();
                Draft.Thresholds = AppearanceThemeConfig.CloneThresholds(_sourceThresholds);
            }
            catch
            {
                // 源字节异常时保持草稿现状（后续保存链有自己的解析校验）。
            }
        }

        /// <summary>
        /// [S05] 会话级清理：移除大小写等价 thresholds 的全部未提交覆盖
        /// （子树/叶字段/删除标记），草稿恢复源文档值，并从撤销/重做历史中
        /// 移除触碰过这些路径的事务（防止快照复活）。**不改源文件已存阈值**。
        /// 返回移除的覆盖条数（0 = 无需清理）。
        /// </summary>
        internal int RemoveStaleThresholdOverrides()
        {
            List<string> stale = _overlay.Keys.Where(IsThresholdsPath).ToList();
            if (stale.Count == 0) return 0;

            foreach (string path in stale)
            {
                _overlay.Remove(path);
            }

            _history.RemoveTransactionsTouching(IsThresholdsPath);
            NormalizeThresholdsToSource();
            return stale.Count;
        }

        private void ApplyOverlayChanges(IReadOnlyList<ThemeOverlayChange> changes, bool useAfter)
        {
            foreach (ThemeOverlayChange change in changes)
            {
                JsonNode? value = useAfter ? change.After : change.Before;
                if (value is null && useAfter == false)
                {
                    // Before 为 null = 该路径此前无覆盖 → 移除覆盖操作本身
                    _overlay.Remove(change.Path);
                    continue;
                }

                _overlay[change.Path] = value?.DeepClone();
            }
        }

        /// <summary>读取某路径当前生效值：覆盖层优先，否则查源 JSON；返回 null 表示无键。</summary>
        public JsonNode? GetEffectiveValue(string jsonPath)
        {
            if (_overlay.TryGetValue(jsonPath, out JsonNode? overlayValue))
            {
                return overlayValue?.DeepClone();
            }

            return GetSourceValue(_sourceJson, jsonPath)?.DeepClone();
        }

        /// <summary>读取某路径的源 JSON 值（忽略覆盖层）；null = 源无键。供"恢复源状态"类副作用使用。</summary>
        public JsonNode? GetSourceValue(string jsonPath) =>
            GetSourceValue(_sourceJson, jsonPath)?.DeepClone();

        /// <summary>某路径是否存在显式覆盖（含编辑中的删除标记）。</summary>
        public bool HasOverride(string jsonPath) => _overlay.ContainsKey(jsonPath);

        private static JsonNode? GetSourceValue(JsonObject root, string jsonPath)
        {
            string[] segments = jsonPath.Split('.');
            JsonNode? current = root;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                if (current is not JsonObject obj || !TryGetKey(obj, segments[i], out _, out current))
                {
                    return null;
                }
            }

            if (current is not JsonObject leaf ||
                !TryGetKey(leaf, segments[^1], out string? actualKey, out JsonNode? value))
            {
                return null;
            }

            return value;
        }

        /// <summary>大小写不敏感地在对象中定位键（现有读取口径），返回实际键名。</summary>
        /// <param name="actualKey">★ 命中时返回对象里**实际存在**的键名（大小写可能与传入的 name 不同）；
        /// 返回 false 时为 null。标注 <see cref="NotNullWhenAttribute"/> 让调用方在 true 分支里
        /// 无需再判空即可把它当作非空键名使用（消除 3 处 CS8604）。</param>
        private static bool TryGetKey(JsonObject obj, string name, [NotNullWhen(true)] out string? actualKey, out JsonNode? value)
        {
            foreach (KeyValuePair<string, JsonNode?> pair in obj)
            {
                if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    actualKey = pair.Key;
                    value = pair.Value;
                    return true;
                }
            }

            actualKey = null;
            value = null;
            return false;
        }

        // ------------------------------------------------------------
        // 保存
        // ------------------------------------------------------------

        /// <summary>源文件是否已被外部修改（摘要不一致）。文件被外部删除不算冲突。</summary>
        public bool HasExternalConflict()
        {
            if (!File.Exists(SourcePath)) return false;
            return !string.Equals(Sha256Of(File.ReadAllBytes(SourcePath)), SourceSha256, StringComparison.Ordinal);
        }

        /// <summary>构造最终保存载荷：无覆盖时与源字节一致；有覆盖时补丁写回。</summary>
        internal (byte[] Payload, IReadOnlyList<string> Diagnostics) BuildPayload()
        {
            // [S05] 保存/另存/导出载荷构建前复用清理入口：thresholds 覆盖不落盘。
            RemoveStaleThresholdOverrides();

            if (_overlay.Count == 0)
            {
                return (_sourceBytes, Array.Empty<string>());
            }

            JsonObject root = (JsonObject)_sourceJson.DeepClone();
            foreach (KeyValuePair<string, JsonNode?> op in _overlay)
            {
                ApplyOverlayOp(root, op.Key, op.Value);
            }

            string json = root.ToJsonString(ThemeManager.CreateSerializerOptions());
            byte[] payload = System.Text.Encoding.UTF8.GetBytes(json);
            return (payload, Array.Empty<string>());
        }

        private static void ApplyOverlayOp(JsonObject root, string path, JsonNode? value)
        {
            string[] segments = path.Split('.');
            JsonObject current = root;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                if (TryGetKey(current, segments[i], out string? existingKey, out JsonNode? existing))
                {
                    if (existing is JsonObject child)
                    {
                        current = child;
                        continue;
                    }

                    // 路径中段被非对象占据：以规范名重建对象（与解析器口径一致的新键写入）
                    current[existingKey] = new JsonObject();
                    current = (JsonObject)current[existingKey]!;
                    continue;
                }

                var created = new JsonObject();
                current[segments[i]] = created;
                current = created;
            }

            string leaf = segments[^1];
            if (TryGetKey(current, leaf, out string? leafKey, out _))
            {
                if (value is null)
                {
                    current.Remove(leafKey);
                }
                else
                {
                    current[leafKey] = value.DeepClone();
                }

                return;
            }

            if (value is null)
            {
                // 删除一个本就不存在的键：无操作
                return;
            }

            current[leaf] = value.DeepClone();
        }

        /// <summary>
        /// 保存当前修订：载荷验证 → 原子写入 → 更新保存基线。
        /// 失败保留原文件与草稿；写盘前不标"已保存"。
        /// </summary>
        /// <param name="overwriteExternalChanges">用户在冲突对话框里明确选择覆盖时为 true。</param>
        public ThemeSaveResult Save(bool overwriteExternalChanges = false)
        {
            _history.CloseOpenTransaction();

            if (IsRecoveredCopy)
            {
                return ThemeSaveResult.Fail("恢复副本必须先另存为新主题。");
            }

            if (!overwriteExternalChanges && HasExternalConflict())
            {
                return ThemeSaveResult.Fail("源文件已被外部修改。", externalConflict: true);
            }

            (byte[] payload, IReadOnlyList<string> diagnostics) = BuildPayload();

            Theme parsed;
            try
            {
                parsed = ParseConfigOnly(payload);
            }
            catch (Exception ex)
            {
                return ThemeSaveResult.Fail("配置验证失败：" + ex.Message);
            }

            if (parsed.Rendering is null || !parsed.Rendering.IsGpuRequested)
            {
                return ThemeSaveResult.Fail("配置验证失败：仅支持 GPU 主题（rendering.backend 必须为 gpu）。");
            }

            IReadOnlyList<string> errors = parsed.Rendering.Validate();
            if (errors.Count > 0)
            {
                return ThemeSaveResult.Fail("配置验证失败：" + string.Join(" ", errors));
            }

            try
            {
                ThemeDocumentStore.WriteThemeJson(ThemeName, System.Text.Encoding.UTF8.GetString(payload));
            }
            catch (Exception ex)
            {
                return ThemeSaveResult.Fail("写入失败：" + ex.Message);
            }

            // 写盘成功后更新基线；保存期间继续的编辑只体现为 Revision 继续前进
            _sourceBytes = payload;
            _sourceJson = ParseRoot(payload);
            _sourceThresholds = parsed.Thresholds is not null
                ? AppearanceThemeConfig.CloneThresholds(parsed.Thresholds)
                : new ThresholdConfig();
            SourceSha256 = Sha256Of(payload);
            SavedRevision = Revision;
            ThemeDocumentStore.DeleteRecovery(ThemeName);
            return ThemeSaveResult.Ok(SourceSha256, diagnostics);
        }

        /// <summary>另存为：新路径写入成功后才切换文档身份；失败保留原身份。</summary>
        public ThemeSaveResult SaveAs(string newThemeName)
        {
            try
            {
                ThemeFileService.ValidateThemeName(newThemeName);
            }
            catch (ArgumentException ex)
            {
                return ThemeSaveResult.Fail("主题名无效：" + ex.Message);
            }

            if (ThemeDocumentStore.Exists(newThemeName))
            {
                return ThemeSaveResult.Fail("同名主题已存在。");
            }

            _history.CloseOpenTransaction();
            (byte[] payload, IReadOnlyList<string> diagnostics) = BuildPayload();

            Theme parsed;
            try
            {
                parsed = ParseConfigOnly(payload);
            }
            catch (Exception ex)
            {
                return ThemeSaveResult.Fail("配置验证失败：" + ex.Message);
            }

            if (parsed.Rendering is null || !parsed.Rendering.IsGpuRequested)
            {
                return ThemeSaveResult.Fail("配置验证失败：仅支持 GPU 主题（rendering.backend 必须为 gpu）。");
            }

            IReadOnlyList<string> errors = parsed.Rendering.Validate();
            if (errors.Count > 0)
            {
                return ThemeSaveResult.Fail("配置验证失败：" + string.Join(" ", errors));
            }

            try
            {
                ThemeDocumentStore.WriteThemeJson(newThemeName, System.Text.Encoding.UTF8.GetString(payload));
            }
            catch (Exception ex)
            {
                return ThemeSaveResult.Fail("写入失败：" + ex.Message);
            }

            ThemeName = newThemeName;
            SourcePath = ThemeDocumentStore.PathOf(newThemeName);
            IsRecoveredCopy = false;
            _sourceBytes = payload;
            _sourceJson = ParseRoot(payload);
            _sourceThresholds = parsed.Thresholds is not null
                ? AppearanceThemeConfig.CloneThresholds(parsed.Thresholds)
                : new ThresholdConfig();
            SourceSha256 = Sha256Of(payload);
            SavedRevision = Revision;
            ThemeDocumentStore.DeleteRecovery(ThemeName);
            return ThemeSaveResult.Ok(SourceSha256, diagnostics);
        }

        // ------------------------------------------------------------
        // 恢复草稿
        // ------------------------------------------------------------

        /// <summary>当前会话的恢复快照（空闲时由窗体持久化）。</summary>
        public ThemeDraftSnapshot CaptureSnapshot()
        {
            _history.CloseOpenTransaction();
            return new ThemeDraftSnapshot
            {
                ThemeName = ThemeName,
                SourcePath = SourcePath,
                SourceSha256 = SourceSha256,
                Revision = Revision,
                SavedRevision = SavedRevision,
                IsRecoveredCopy = IsRecoveredCopy,
                Overlay = new List<ThemeOverlayChange>(
                    _overlay.Select(pair => new ThemeOverlayChange(pair.Key, null, pair.Value?.DeepClone()))),
                DraftConfig = AppearanceThemeConfig.CloneConfig(Draft)
            };
        }

        /// <summary>
        /// 从恢复快照重建会话。源文件摘要一致 → 干净恢复；
        /// 摘要冲突或源文件缺失 → 打开**恢复副本**（草稿配置成为新源，不自动覆盖任何文件）。
        /// </summary>
        public static (ThemeDocumentSession Session, bool ConflictCopied) Restore(ThemeDraftSnapshot snapshot)
        {
            byte[] source;
            string path;
            try
            {
                path = ThemeDocumentStore.PathOf(snapshot.ThemeName);
                source = File.Exists(path) ? File.ReadAllBytes(path) : Array.Empty<byte>();
            }
            catch
            {
                source = Array.Empty<byte>();
                path = ThemeDocumentStore.PathOf(snapshot.ThemeName);
            }

            bool clean = source.Length > 0 &&
                string.Equals(Sha256Of(source), snapshot.SourceSha256, StringComparison.Ordinal);

            if (clean)
            {
                ThemeDocumentSession session = new(snapshot.ThemeName, path, source)
                {
                    Revision = snapshot.Revision,
                    SavedRevision = snapshot.SavedRevision,
                    IsRecoveredCopy = snapshot.IsRecoveredCopy
                };
                foreach (ThemeOverlayChange change in snapshot.Overlay)
                {
                    session._overlay[change.Path] = change.After?.DeepClone();
                }

                AppearanceThemeConfig.RestoreConfig(session.Draft, snapshot.DraftConfig);
                session.Draft.BuildFonts();
                // [S05] 恢复快照里可能带着清理前的 thresholds 覆盖，重建后复用清理入口；
                // 冲突副本分支不做清理（草稿成为新源，阈值已烘进源字节——不猜原值，保留并标注）。
                session.RemoveStaleThresholdOverrides();
                return (session, ConflictCopied: false);
            }

            // 冲突副本：以快照里的草稿配置为新源（不触碰磁盘上的任何主题文件）
            byte[] copyBytes = System.Text.Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(snapshot.DraftConfig, ThemeManager.CreateSerializerOptions()));
            ThemeDocumentSession copy = new(snapshot.ThemeName, path, copyBytes)
            {
                Revision = snapshot.Revision,
                SavedRevision = 0,
                IsRecoveredCopy = true
            };
            return (copy, ConflictCopied: true);
        }

        internal static string Sha256Of(byte[] bytes)
        {
            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
    }
}
