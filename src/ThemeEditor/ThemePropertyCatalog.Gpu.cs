using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiteMonitor.Rendering;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.src.Core;

namespace LiteMonitor.ThemeEditor
{
    /// <summary>编辑目标：统一锁定为 GPU 主效果。</summary>
    public enum ThemeEditTarget
    {
        GpuMain = 1
    }

    /// <summary>
    /// 基于 <see cref="ThemeSchemaRegistry"/> 动态驱动的 GPU 属性目录：
    /// - 开放 6 大着色器家族一键切换（<c>rendering.family</c>）；
    /// - 按家族展示所有适用参数并标注基础/高级光学分层；
    /// - 全量开放 <c>layout.*</c>、<c>font.*</c> 与 <c>color.*</c> 调色板编辑，取消旧版预设锁死。
    /// </summary>
    public static partial class ThemePropertyCatalog
    {
        private static readonly Dictionary<
            (ShaderFamily Family, bool Toolbar, bool NamedPreset),
            IReadOnlyList<ThemePropertyDescriptor>> s_gpuPropertyCache = new();

        private static readonly object s_gpuPropertyCacheLock = new();

        /// <summary>按草稿取 GPU 主题属性集（非 GPU 主题返回空集）。</summary>
        public static IReadOnlyList<ThemePropertyDescriptor> GetProperties(
            Theme theme,
            ThemeEditTarget target = ThemeEditTarget.GpuMain)
        {
            ArgumentNullException.ThrowIfNull(theme);

            if (ThemeKindClassifier.FromTheme(theme) != ThemeKind.Gpu)
            {
                return Array.Empty<ThemePropertyDescriptor>();
            }

            ShaderFamily family = theme.Rendering?.ResolveFamily() ?? ShaderFamily.LiquidGlass;
            bool namedPreset = IsNamedVisualPreset(theme);
            bool toolbar = !namedPreset && family == ShaderFamily.LiquidGlass && IsFloatingToolbar(theme);
            var cacheKey = (family, toolbar, namedPreset);
            lock (s_gpuPropertyCacheLock)
            {
                if (s_gpuPropertyCache.TryGetValue(cacheKey, out IReadOnlyList<ThemePropertyDescriptor>? cached))
                {
                    return cached;
                }
            }

            var list = new List<ThemePropertyDescriptor>
            {
                BuildFamilyDescriptor()
            };

            // 从统一 Schema 注册表按家族生成全部参数（保留基础/高级分层与中文显示名）
            foreach (ThemeParameterSpec spec in ThemeSchemaRegistry.GetParametersForFamily(family))
            {
                if (spec.Key == "liveBackground" || spec.Key == "visualPreset")
                {
                    continue;
                }

                if (spec.Key == "glassStyle" && namedPreset)
                {
                    continue;
                }

                list.Add(CreateFromSchema(spec, family, toolbar));
            }

            // 兼容旧视觉预设项（高级层保留，兼容既有测试与历史主题迁移）
            list.Add(VisualPreset(ThemeSchemaRegistry.ToLegacyMaterialId(family)));

            // 所有 6 大着色器家族统一开放布局、字体与全套调色板！
            list.AddRange(_sharedBase.Where(p => p.JsonPath.StartsWith("layout.", StringComparison.Ordinal)));
            list.AddRange(_sharedBase.Where(p => p.JsonPath.StartsWith("font.", StringComparison.Ordinal)));
            list.AddRange(_sharedBase.Where(p => p.JsonPath.StartsWith("color.", StringComparison.Ordinal)));

            IReadOnlyList<ThemePropertyDescriptor> frozen = list.ToArray();
            lock (s_gpuPropertyCacheLock)
            {
                s_gpuPropertyCache[cacheKey] = frozen;
            }
            return frozen;
        }

        public static ThemeEditTarget DefaultTarget(Theme theme) => ThemeEditTarget.GpuMain;

        private static ThemePropertyDescriptor BuildFamilyDescriptor()
        {
            string[] choices = ThemeSchemaRegistry.Families.Select(f => f.Id).ToArray();
            return new ThemePropertyDescriptor
            {
                DisplayName = "着色器家族",
                JsonPath = "rendering.family",
                Group = "GPU 家族与背景",
                Scope = ThemePropertyScope.GpuMain,
                EditorKind = ThemePropertyEditorKind.Choice,
                Invalidation = ThemePropertyInvalidation.Rendering,
                Tier = ThemeParameterTier.Basic,
                Choices = choices,
                Getter = theme => ThemeSchemaRegistry.ToFamilyId(theme.Rendering?.ResolveFamily() ?? ShaderFamily.LiquidGlass),
                Setter = (theme, value) =>
                {
                    theme.Rendering ??= new ThemeRenderingConfig();
                    string familyId = ChoiceText(value, choices);
                    theme.Rendering.Family = familyId;
                    if (ThemeSchemaRegistry.TryParseFamily(familyId, out ShaderFamily fam))
                    {
                        theme.Rendering.Material = ThemeSchemaRegistry.ToLegacyMaterialId(fam);
                    }
                },
                SideEffects = (_, value) =>
                {
                    string familyId = ChoiceText(value, choices);
                    if (!ThemeSchemaRegistry.TryParseFamily(familyId, out ShaderFamily fam))
                    {
                        return Array.Empty<ThemeFieldEdit>();
                    }

                    ShaderFamilySpec spec = ThemeSchemaRegistry.GetFamilySpec(fam);
                    string legacyMat = spec.LegacyMaterial;
                    string defaultBg = ThemeSchemaRegistry.ToBackdropModeId(spec.DefaultBackdropMode);
                    return
                    [
                        new ThemeFieldEdit(
                            "rendering.material",
                            JsonValue.Create(legacyMat),
                            theme =>
                            {
                                theme.Rendering ??= new ThemeRenderingConfig();
                                theme.Rendering.Material = legacyMat;
                            }),
                        new ThemeFieldEdit(
                            "rendering.parameters.backdropMode",
                            JsonValue.Create(defaultBg),
                            theme => WriteParameter(theme, "backdropMode", JsonSerializer.SerializeToElement(defaultBg))),
                        new ThemeFieldEdit(
                            "rendering.parameters.visualPreset",
                            null,
                            theme => theme.Rendering?.Parameters.Remove("visualPreset"))
                    ];
                },
                DefaultGetter = () => "liquid_glass",
                ToJson = value => JsonValue.Create(ChoiceText(value, choices))
            };
        }

        private static ThemePropertyDescriptor CreateFromSchema(
            ThemeParameterSpec spec,
            ShaderFamily family,
            bool toolbar)
        {
            string group = CategoryToGroup(spec.Category);
            bool isMotion = spec.Section == ThemeParameterSection.Motion;
            string jsonPath = (isMotion ? "rendering.motion." : "rendering.parameters.") + spec.Key;
            object defaultValue = ResolveFamilyDefault(spec, family, toolbar);

            switch (spec.ValueKind)
            {
                case ThemeParameterValueKind.Boolean:
                {
                    bool defBool = Convert.ToBoolean(defaultValue, CultureInfo.InvariantCulture);
                    return new ThemePropertyDescriptor
                    {
                        DisplayName = spec.LabelZh,
                        JsonPath = jsonPath,
                        Group = group,
                        Scope = ThemePropertyScope.GpuMain,
                        EditorKind = ThemePropertyEditorKind.Boolean,
                        Invalidation = ThemePropertyInvalidation.Rendering,
                        Tier = spec.Tier,
                        Getter = theme => (isMotion ? ReadMotionBool(theme, spec.Key) : ReadParameterBool(theme, spec.Key)) ?? defBool,
                        Setter = (theme, value) =>
                        {
                            bool flag = value is bool b && b;
                            if (isMotion) WriteMotion(theme, spec.Key, JsonSerializer.SerializeToElement(flag));
                            else WriteParameter(theme, spec.Key, JsonSerializer.SerializeToElement(flag));
                        },
                        DefaultGetter = () => defBool,
                        ToJson = v => JsonValue.Create(v is bool b && b)
                    };
                }

                case ThemeParameterValueKind.Enum:
                {
                    IReadOnlyList<string> choices = spec.EnumValues ?? Array.Empty<string>();
                    string defText = Convert.ToString(defaultValue, CultureInfo.InvariantCulture) ?? (choices.Count > 0 ? choices[0] : string.Empty);
                    return new ThemePropertyDescriptor
                    {
                        DisplayName = spec.LabelZh,
                        JsonPath = jsonPath,
                        Group = group,
                        Scope = ThemePropertyScope.GpuMain,
                        EditorKind = ThemePropertyEditorKind.Choice,
                        Invalidation = spec.Key == "headerPlacement"
                            ? ThemePropertyInvalidation.Layout
                            : ThemePropertyInvalidation.Rendering,
                        Tier = spec.Tier,
                        Choices = choices,
                        Getter = theme => ReadParameterString(theme, spec.Key) ?? defText,
                        Setter = (theme, value) => WriteParameter(
                            theme,
                            spec.Key,
                            JsonSerializer.SerializeToElement(ChoiceText(value, choices))),
                        DefaultGetter = () => defText,
                        ToJson = v => JsonValue.Create(ChoiceText(v, choices))
                    };
                }

                case ThemeParameterValueKind.Integer:
                {
                    int defInt = Convert.ToInt32(defaultValue, CultureInfo.InvariantCulture);
                    return new ThemePropertyDescriptor
                    {
                        DisplayName = spec.LabelZh,
                        JsonPath = jsonPath,
                        Group = group,
                        Scope = ThemePropertyScope.GpuMain,
                        EditorKind = ThemePropertyEditorKind.Number,
                        Invalidation = ThemePropertyInvalidation.Rendering,
                        Tier = spec.Tier,
                        Minimum = spec.Min,
                        Maximum = spec.Max,
                        Getter = theme => (double)((isMotion ? ReadMotionInt(theme, spec.Key) : ReadParameterInt(theme, spec.Key)) ?? defInt),
                        Setter = (theme, value) =>
                        {
                            int intVal = (int)Math.Round(ToDouble(value));
                            if (isMotion) WriteMotion(theme, spec.Key, JsonSerializer.SerializeToElement(intVal));
                            else WriteParameter(theme, spec.Key, JsonSerializer.SerializeToElement(intVal));
                        },
                        DefaultGetter = () => (double)defInt,
                        ToJson = v => JsonValue.Create((int)Math.Round(ToDouble(v)))
                    };
                }

                default:
                {
                    double defNum = Convert.ToDouble(defaultValue, CultureInfo.InvariantCulture);
                    return new ThemePropertyDescriptor
                    {
                        DisplayName = spec.LabelZh,
                        JsonPath = jsonPath,
                        Group = group,
                        Scope = ThemePropertyScope.GpuMain,
                        EditorKind = ThemePropertyEditorKind.Number,
                        Invalidation = ThemePropertyInvalidation.Rendering,
                        Tier = spec.Tier,
                        Minimum = spec.Min,
                        Maximum = spec.Max,
                        Getter = theme => ReadParameter(theme, spec.Key) ?? defNum,
                        Setter = (theme, value) => WriteParameter(theme, spec.Key, JsonSerializer.SerializeToElement(ToDouble(value))),
                        DefaultGetter = () => defNum,
                        ToJson = v => JsonValue.Create(ToDouble(v))
                    };
                }
            }
        }

        private static object ResolveFamilyDefault(ThemeParameterSpec spec, ShaderFamily family, bool toolbar)
        {
            if (toolbar)
            {
                return spec.Key switch
                {
                    "cornerRadius" => 30.0,
                    "thickness" => 8.0,
                    "refraction" => 8.0,
                    "fogStrength" => 0.16,
                    "tintStrength" => 0.038,
                    "shadowRadius" => 30.0,
                    "highlight" => 0.72,
                    "shadow" => 0.115,
                    _ => spec.GetDefaultFor(family)
                };
            }

            return spec.GetDefaultFor(family);
        }

        private static string CategoryToGroup(string category) => category switch
        {
            "backdrop" => "GPU 家族与背景",
            "surface" => "GPU 几何与表面",
            "optics" => "液态玻璃光学",
            "lighting" => "光照与阴影",
            "bloom" => "自发光与 Bloom",
            "post" => "家族专属质感",
            "bars" => "进度条样式",
            "sparkline" => "迷你趋势图",
            "motion" => "GPU 动效",
            _ => "GPU 材质"
        };

        private static bool IsFloatingToolbar(Theme theme)
        {
            if (theme.Rendering?.Parameters is not { } parameters ||
                !parameters.TryGetValue("glassStyle", out JsonElement value) ||
                value.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            return string.Equals(
                value.GetString()?.Trim(),
                ThemeRenderingConfig.FloatingToolbarGlassStyle,
                StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsNamedVisualPreset(Theme theme)
        {
            string? preset = theme.Rendering is null
                ? null
                : ReadParameterString(theme, "visualPreset")?.Trim();
            return preset is not null &&
                (string.Equals(preset, ThemeRenderingConfig.NebulaAuroraVisualPreset, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(preset, ThemeRenderingConfig.NixieBrassVisualPreset, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(preset, ThemeRenderingConfig.CrtPhosphorVisualPreset, StringComparison.OrdinalIgnoreCase));
        }

        private static ThemePropertyDescriptor VisualPreset(string material)
        {
            string[] choices = material == ThemeRenderingConfig.LiquidGlassMaterial
                ? [ThemeRenderingConfig.DefaultVisualPreset,
                   ThemeRenderingConfig.NebulaAuroraVisualPreset]
                : [ThemeRenderingConfig.DefaultVisualPreset,
                   ThemeRenderingConfig.NixieBrassVisualPreset,
                   ThemeRenderingConfig.CrtPhosphorVisualPreset];
            return new ThemePropertyDescriptor
            {
                DisplayName = "兼容视觉预设",
                JsonPath = "rendering.parameters.visualPreset",
                Group = "GPU 家族与背景",
                Scope = ThemePropertyScope.GpuMain,
                EditorKind = ThemePropertyEditorKind.Choice,
                Invalidation = ThemePropertyInvalidation.Rendering,
                Tier = ThemeParameterTier.Advanced,
                Choices = choices,
                Getter = theme => ReadParameterString(theme, "visualPreset")?.Trim() ??
                    ThemeRenderingConfig.DefaultVisualPreset,
                Setter = (theme, value) =>
                {
                    theme.Rendering ??= new ThemeRenderingConfig();
                    string preset = ChoiceText(value, choices);
                    if (string.Equals(preset, ThemeRenderingConfig.DefaultVisualPreset, StringComparison.OrdinalIgnoreCase))
                    {
                        theme.Rendering.Parameters.Remove("visualPreset");
                        return;
                    }
                    theme.Rendering.Parameters["visualPreset"] = JsonSerializer.SerializeToElement(preset);
                },
                SideEffects = (session, value) =>
                {
                    string preset = ChoiceText(value, choices);
                    var edits = new List<ThemeFieldEdit>();
                    if (string.Equals(preset, ThemeRenderingConfig.DefaultVisualPreset, StringComparison.OrdinalIgnoreCase))
                    {
                        JsonNode? liveBefore = session.GetSourceValue("rendering.parameters.liveBackground");
                        edits.Add(new ThemeFieldEdit(
                            "rendering.parameters.liveBackground", liveBefore,
                            theme => RestoreParameter(theme, "liveBackground", liveBefore)));
                        JsonNode? glassBefore = session.GetSourceValue("rendering.parameters.glassStyle");
                        edits.Add(new ThemeFieldEdit(
                            "rendering.parameters.glassStyle", glassBefore,
                            theme => RestoreParameter(theme, "glassStyle", glassBefore)));
                        return edits;
                    }

                    edits.Add(new ThemeFieldEdit(
                        "rendering.parameters.liveBackground", JsonValue.Create(false),
                        theme =>
                        {
                            theme.Rendering ??= new ThemeRenderingConfig();
                            theme.Rendering.Parameters["liveBackground"] = JsonSerializer.SerializeToElement(false);
                        }));
                    if (string.Equals(preset, ThemeRenderingConfig.NebulaAuroraVisualPreset, StringComparison.OrdinalIgnoreCase))
                    {
                        edits.Add(new ThemeFieldEdit(
                            "rendering.parameters.glassStyle", null,
                            theme => theme.Rendering?.Parameters.Remove("glassStyle")));
                    }
                    return edits;
                },
                DefaultGetter = () => ThemeRenderingConfig.DefaultVisualPreset,
                ToJson = value =>
                {
                    string preset = ChoiceText(value, choices);
                    return string.Equals(preset, ThemeRenderingConfig.DefaultVisualPreset, StringComparison.OrdinalIgnoreCase)
                        ? null
                        : JsonValue.Create(preset);
                }
            };
        }

        private static string ChoiceText(object? value, IReadOnlyList<string> choices)
        {
            if (value is int index && index >= 0 && index < choices.Count)
            {
                return choices[index];
            }

            if (value is string text)
            {
                for (int i = 0; i < choices.Count; i++)
                {
                    if (string.Equals(choices[i], text.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        return choices[i];
                    }
                }
            }

            return choices.Count > 0 ? choices[0] : string.Empty;
        }

        private static void RestoreParameter(Theme theme, string key, JsonNode? snapshot)
        {
            if (snapshot is null)
            {
                theme.Rendering?.Parameters.Remove(key);
                return;
            }

            theme.Rendering ??= new ThemeRenderingConfig();
            theme.Rendering.Parameters[key] = JsonSerializer.SerializeToElement(snapshot);
        }

        private static double? ReadParameter(Theme theme, string key)
        {
            if (theme.Rendering?.Parameters is null) return null;
            if (!theme.Rendering.Parameters.TryGetValue(key, out JsonElement el)) return null;
            return el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d) && double.IsFinite(d) ? d : null;
        }

        private static int? ReadParameterInt(Theme theme, string key)
        {
            if (theme.Rendering?.Parameters is null) return null;
            if (!theme.Rendering.Parameters.TryGetValue(key, out JsonElement el)) return null;
            return el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) ? v : null;
        }

        private static bool? ReadParameterBool(Theme theme, string key)
        {
            if (theme.Rendering?.Parameters is null) return null;
            if (!theme.Rendering.Parameters.TryGetValue(key, out JsonElement el)) return null;
            return el.ValueKind is JsonValueKind.True or JsonValueKind.False ? el.GetBoolean() : null;
        }

        private static string? ReadParameterString(Theme theme, string key)
        {
            if (theme.Rendering?.Parameters is null) return null;
            if (!theme.Rendering.Parameters.TryGetValue(key, out JsonElement el)) return null;
            return el.ValueKind == JsonValueKind.String ? el.GetString() : null;
        }

        private static void WriteParameter(Theme theme, string key, JsonElement value)
        {
            theme.Rendering ??= new ThemeRenderingConfig();
            theme.Rendering.Parameters[key] = value;
        }

        private static bool? ReadMotionBool(Theme theme, string key)
        {
            if (theme.Rendering?.Motion is null) return null;
            if (!theme.Rendering.Motion.TryGetValue(key, out JsonElement el)) return null;
            return el.ValueKind is JsonValueKind.True or JsonValueKind.False ? el.GetBoolean() : null;
        }

        private static int? ReadMotionInt(Theme theme, string key)
        {
            if (theme.Rendering?.Motion is null) return null;
            if (!theme.Rendering.Motion.TryGetValue(key, out JsonElement el)) return null;
            return el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) ? v : null;
        }

        private static void WriteMotion(Theme theme, string key, JsonElement value)
        {
            theme.Rendering ??= new ThemeRenderingConfig();
            theme.Rendering.Motion[key] = value;
        }

        private static double ToDouble(object? value) => value switch
        {
            double d => d,
            float f => f,
            int i => i,
            long l => l,
            decimal m => (double)m,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
            _ => 0.0
        };
    }
}
