using MongoDB.Driver;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Infrastructure.Persistence;

/// <summary>
/// 插件条目上「跟着最新已发布版本走」的那几个字段。发布、撤回、强制下架三处都要写,
/// 集中在这里,免得加一个字段漏掉一处。
/// </summary>
public static class PluginLatest
{
    /// <summary>让条目跟到这个版本。</summary>
    /// <param name="latest">最新的已发布版本;一个都没有时为 null,这几个字段随之清空。</param>
    public static UpdateDefinition<Plugin> Follow(PluginVersion? latest) =>
        Builders<Plugin>.Update
                        .Set(p => p.LatestVersion, latest?.Version)
                        .Set(p => p.LatestApiLevel, latest?.ApiLevel)
                        .Set(p => p.LatestMinHostVersion, latest?.MinHostVersion)
                        // 最新版本没带图标就是没有,不留着旧版本的:图标与清单里的名称、主页一样,
                        // 展示的必须是最新版本里真有的东西,作者想去掉图标时也只要发一版不带的。
                        .Set(p => p.IconSha256, latest?.IconSha256);
}
