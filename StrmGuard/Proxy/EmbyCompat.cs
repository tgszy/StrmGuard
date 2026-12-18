using System;
using System.Reflection;

namespace StrmGuard.Proxy
{
    /// <summary>
    /// Emby 内部结构的兼容层。
    ///
    /// 插件有两处必须摸 Emby 的私有成员（ProviderManager 的元数据获取器集合、获取器实例上的 HttpClient 字段），
    /// 这些东西不在公开 SDK 里，Emby 换版本就可能改名。以前反射调用散在 ProviderProxy 各处，
    /// 一旦某版本改名，报错栈指到的地方和真正的版本差异对不上。
    /// 现在统一从这里进出：查询失败一律返回 null，调用方按「拿不到就跳过」处理，不让插件崩。
    /// </summary>
    internal static class EmbyCompat
    {
        private const BindingFlags AnyInstance =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>按名字找字段，找不到返回 null（不抛）。</summary>
        public static FieldInfo FindField(Type type, string name, bool declaredOnly = false)
        {
            if (type == null || string.IsNullOrEmpty(name))
            {
                return null;
            }

            try
            {
                var flags = declaredOnly ? AnyInstance | BindingFlags.DeclaredOnly : AnyInstance;
                return type.GetField(name, flags);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>按名字找属性，找不到返回 null（不抛）。</summary>
        public static PropertyInfo FindProperty(Type type, string name)
        {
            if (type == null || string.IsNullOrEmpty(name))
            {
                return null;
            }

            try
            {
                return type.GetProperty(name, AnyInstance);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>读字段值，字段不存在或读失败都返回 null。</summary>
        public static object ReadField(object instance, FieldInfo field)
        {
            if (instance == null || field == null)
            {
                return null;
            }

            try
            {
                return field.GetValue(instance);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>读属性值，属性不存在或读失败都返回 null。</summary>
        public static object ReadProperty(object instance, PropertyInfo property)
        {
            if (instance == null || property == null || !property.CanRead)
            {
                return null;
            }

            try
            {
                return property.GetValue(instance, null);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>写字段值，失败返回 false（不让反射异常冒到调用方）。</summary>
        public static bool WriteField(object instance, FieldInfo field, object value)
        {
            if (instance == null || field == null)
            {
                return false;
            }

            try
            {
                field.SetValue(instance, value);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>往上找带 HttpClient 字段的那层基类（Emby 各版本继承深度不同）。</summary>
        public static FieldInfo FindHttpClientField(Type providerType)
        {
            for (var type = providerType; type != null && type != typeof(object); type = type.BaseType)
            {
                var field = FindField(type, "HttpClient", true);
                if (field != null && typeof(MediaBrowser.Common.Net.IHttpClient).IsAssignableFrom(field.FieldType))
                {
                    return field;
                }
            }

            return null;
        }
    }
}
