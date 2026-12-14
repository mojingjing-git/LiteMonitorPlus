using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.src.Core;

namespace LiteMonitor.ThemeEditor
{
    /// <summary>
    /// 主题配置图深拷贝工具：只拷贝配置属性与各层扩展数据，不碰运行期字体字段。
    /// </summary>
    public static class AppearanceThemeConfig
    {
        public static Theme CloneConfig(Theme source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));

            return new Theme
            {
                Name = source.Name,
                Version = source.Version,
                Layout = source.Layout != null ? (LayoutConfig)CloneObject(source.Layout) : new LayoutConfig(),
                Font = source.Font != null ? (FontConfig)CloneObject(source.Font) : new FontConfig(),
                Thresholds = source.Thresholds != null ? (ThresholdConfig)CloneObject(source.Thresholds) : new ThresholdConfig(),
                Color = source.Color != null ? (ColorConfig)CloneObject(source.Color) : new ColorConfig(),
                Backdrop = source.Backdrop != null ? (BackdropConfig)CloneObject(source.Backdrop) : null,
                Rendering = source.Rendering != null ? CloneRendering(source.Rendering) : null,
                ExtensionData = CloneDictionary(source.ExtensionData)
            };
        }

        public static void RestoreConfig(Theme target, Theme snapshot)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));

            target.Name = snapshot.Name;
            target.Version = snapshot.Version;

            if (snapshot.Layout == null) target.Layout = new LayoutConfig();
            else if (target.Layout == null) target.Layout = (LayoutConfig)CloneObject(snapshot.Layout);
            else CopyInto(target.Layout, snapshot.Layout);

            if (snapshot.Font == null) target.Font = new FontConfig();
            else if (target.Font == null) target.Font = (FontConfig)CloneObject(snapshot.Font);
            else CopyInto(target.Font, snapshot.Font);

            if (snapshot.Thresholds == null) target.Thresholds = new ThresholdConfig();
            else if (target.Thresholds == null) target.Thresholds = (ThresholdConfig)CloneObject(snapshot.Thresholds);
            else CopyInto(target.Thresholds, snapshot.Thresholds);

            if (snapshot.Color == null) target.Color = new ColorConfig();
            else if (target.Color == null) target.Color = (ColorConfig)CloneObject(snapshot.Color);
            else CopyInto(target.Color, snapshot.Color);

            if (snapshot.Backdrop == null) target.Backdrop = null;
            else if (target.Backdrop == null) target.Backdrop = (BackdropConfig)CloneObject(snapshot.Backdrop);
            else CopyInto(target.Backdrop, snapshot.Backdrop);

            if (snapshot.Rendering == null) target.Rendering = null;
            else if (target.Rendering == null) target.Rendering = CloneRendering(snapshot.Rendering);
            else CopyInto(target.Rendering, snapshot.Rendering);

            target.ExtensionData = CloneDictionary(snapshot.ExtensionData);
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, PropertyInfo[]> s_writablePropsCache = new();

        public static ThemeRenderingConfig CloneRendering(ThemeRenderingConfig source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            return (ThemeRenderingConfig)CloneObject(source);
        }

        internal static ThresholdConfig CloneThresholds(ThresholdConfig source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            return (ThresholdConfig)CloneObject(source);
        }

        private static object CloneObject(object source)
        {
            object clone = Activator.CreateInstance(source.GetType())!;
            CopyInto(clone, source);
            return clone;
        }

        private static void CopyInto(object target, object source)
        {
            PropertyInfo[] props = s_writablePropsCache.GetOrAdd(source.GetType(), static type =>
            {
                var all = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
                var list = new List<PropertyInfo>(all.Length);
                foreach (PropertyInfo p in all)
                {
                    if (!p.CanRead || p.SetMethod == null || !p.SetMethod.IsPublic) continue;
                    if (p.GetIndexParameters().Length > 0) continue;
                    list.Add(p);
                }
                return list.ToArray();
            });
            foreach (PropertyInfo p in props)
            {
                p.SetValue(target, CloneValue(p.GetValue(source)));
            }
        }

        private static object? CloneValue(object? value)
        {
            if (value == null) return null;

            Type t = value.GetType();
            if (value is string || t.IsPrimitive || t.IsEnum || t.IsValueType) return value;

            if (value is IDictionary dict)
            {
                var cloneDict = (IDictionary)Activator.CreateInstance(t)!;
                foreach (DictionaryEntry entry in dict)
                    cloneDict[entry.Key] = CloneValue(entry.Value);
                return cloneDict;
            }

            if (value is IList list)
            {
                var cloneList = (IList)Activator.CreateInstance(t)!;
                foreach (object? item in list)
                    cloneList.Add(CloneValue(item));
                return cloneList;
            }

            if (t.IsClass) return CloneObject(value);

            return value;
        }

        private static Dictionary<string, JsonElement> CloneDictionary(Dictionary<string, JsonElement>? source)
        {
            var clone = new Dictionary<string, JsonElement>();
            if (source == null) return clone;
            foreach (KeyValuePair<string, JsonElement> kv in source) clone[kv.Key] = kv.Value;
            return clone;
        }
    }
}
