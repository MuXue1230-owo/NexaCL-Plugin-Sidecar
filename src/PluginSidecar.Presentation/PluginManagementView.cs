using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using Nexa.Plugin.Bootstrap.V1;
using Nexa.Plugin.Sdk.Abi100.Data;
using Nexa.Sidecar.Protocol;
using Nexa.Xsr.Renderer.Nxml;
using PluginSidecar.Application;

namespace PluginSidecar.Presentation;

public sealed record PluginManagementPolicy(bool DeveloperMode, bool SafeMode, bool EngineReady, bool Busy, string Status)
{
    public bool CanImport => DeveloperMode && !SafeMode && EngineReady && !Busy;
}

/// <summary>Trusted Worker effects. Implementations own package consent and offline-installation changes.</summary>
public interface IPluginManagementActions
{
    ValueTask ImportDeveloperPackageAsync(CancellationToken token);
    ValueTask DisableAsync(PluginIdentity exactLoad, CancellationToken token);
}

public sealed record PluginManagementLabels(string Title = "插件", string Import = "加载开发包", string Disable = "停用");
// NavigationAnchor is retained for callers compiled against earlier API versions. Market now owns the entry.
public sealed record PluginManagementOptions(Func<PluginManagementPolicy> ReadPolicy, IPluginManagementActions Actions,
    PluginManagementLabels? Labels = null, string NavigationAnchor = "#NavigationSettings");

internal enum PluginManagementActionKind { Import, Disable, OpenPage }
internal sealed record PluginManagementAction(PluginManagementActionKind Kind, PluginIdentity? Owner = null, QualifiedId? Page = null);

/// <summary>Local controls live outside all guest replacement and contribution targets.</summary>
internal sealed class PluginManagementView : IPluginHostView
{
    internal const string Command = "nexa.plugins.manage";
    private readonly Dictionary<string, PluginManagementAction> _actions = new(StringComparer.Ordinal);
    public SidecarNxmlDocument Document { get; }
    public IReadOnlyDictionary<string, string> Model { get; }
    internal string PublicationEpoch { get; }
    internal PluginManagementPolicy? EmptyPolicy { get; }
    internal string WorkspaceTarget { get; }
    internal bool TryResolve(string token, out PluginManagementAction? action) => _actions.TryGetValue(token, out action);

    internal PluginManagementView(PluginPresentation snapshot, IReadOnlyCollection<PluginIdentity> active,
        IReadOnlyList<PluginPreparedView> pages, PluginManagementPolicy policy, PluginManagementOptions options, string epoch)
    {
        PublicationEpoch = epoch;
        if (snapshot.Plugins.IsEmpty && snapshot.Pages.IsEmpty && active.Count == 0 && pages.Count == 0)
            EmptyPolicy = policy;
        var labels = options.Labels ?? new();
        string key = "PluginManager_" + epoch, slot = "PluginWorkspace_" + epoch;
        WorkspaceTarget = "#" + key + "/#" + slot;
        Dictionary<string, string> model = new(StringComparer.Ordinal);
        string Data(string value) { string name = "m" + model.Count; model.Add(name, value); return "{data " + name + "}"; }
        string Action(PluginManagementAction action, string identity)
        {
            string token = "m_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(epoch + ":" + identity))).ToLowerInvariant();
            _actions.Add(token, action); return token;
        }
        var output = new StringBuilder();
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings { OmitXmlDeclaration = true }))
        {
            writer.WriteStartElement("nxml-page"); writer.WriteStartElement("Page");
            writer.WriteAttributeString("Key", key); writer.WriteAttributeString("Label", Data(labels.Title));
            writer.WriteStartElement("StackPanel"); writer.WriteAttributeString("Scroll", "true");
            writer.WriteAttributeString("Spacing", "16"); writer.WriteAttributeString("Padding", "24");
            if (policy.Status.Length > 0) Text(policy.Status);
            else if (snapshot.Plugins.IsEmpty)
            {
                writer.WriteStartElement("StackPanel"); writer.WriteAttributeString("Background", "#F4F6FA");
                writer.WriteAttributeString("CornerRadius", "14");
                writer.WriteStartElement("StackPanel"); writer.WriteAttributeString("Padding", "28");
                writer.WriteAttributeString("Spacing", "12");
                PluginIcon("40", centered: true);
                Text("暂无已加载的插件", centered: true);
                writer.WriteEndElement(); writer.WriteEndElement();
            }
            Button(labels.Import, Action(new(PluginManagementActionKind.Import), "import"), policy.CanImport, "lucide/package-plus", hideDisabled: true);
            writer.WriteStartElement("Dynamic"); writer.WriteAttributeString("Key", slot); writer.WriteEndElement();
            foreach (var plugin in snapshot.Plugins.OrderBy(p => p.Id, StringComparer.Ordinal))
            {
                writer.WriteStartElement("StackPanel"); writer.WriteAttributeString("CornerRadius", "14");
                writer.WriteAttributeString("Background", "#FFFFFF");
                writer.WriteAttributeString("Border", "#DAE1EB"); writer.WriteAttributeString("BorderWidth", "1");
                writer.WriteStartElement("StackPanel"); writer.WriteAttributeString("Padding", "16"); writer.WriteAttributeString("Spacing", "10");
                writer.WriteStartElement("StackPanel"); writer.WriteAttributeString("Orientation", "Horizontal"); writer.WriteAttributeString("Spacing", "14");
                PluginIcon("32");
                writer.WriteStartElement("StackPanel"); writer.WriteAttributeString("Weight", "1"); writer.WriteAttributeString("Spacing", "4");
                writer.WriteAttributeString("VerticalAlignment", "Center");
                Text(plugin.Id, heading: true);
                Text("版本 " + plugin.Version + " · " + StateLabel(plugin.State));
                writer.WriteEndElement();
                var owner = active.SingleOrDefault(p => p.PluginId == plugin.Id);
                if (owner is not null)
                    Button(labels.Disable, Action(new(PluginManagementActionKind.Disable, owner), "disable:" + owner.LoadInstanceId.ToString("N")),
                        !policy.Busy, compact: true);
                writer.WriteEndElement();
                if (plugin.Error is { Length: > 0 }) Text(plugin.Error);
                writer.WriteEndElement(); writer.WriteEndElement();
            }
            foreach (var page in pages)
                Button(snapshot.Pages.Single(p => p.Owner == page.Owner && p.Page.Id == page.Page).Title,
                    Action(new(PluginManagementActionKind.OpenPage, page.Owner, page.Page), "page:" + page.Owner.LoadInstanceId.ToString("N") + ":" + page.Page.Value),
                    !policy.Busy, "lucide/chevron-right");
            writer.WriteEndElement(); writer.WriteEndElement(); writer.WriteEndElement();
            void PluginIcon(string size, bool centered = false)
            {
                writer.WriteStartElement("Image"); writer.WriteAttributeString("Source", "lucide/blocks");
                writer.WriteAttributeString("Width", size); writer.WriteAttributeString("Height", size);
                writer.WriteAttributeString("Foreground", "#305791"); writer.WriteAttributeString("VerticalAlignment", "Center");
                if (centered) writer.WriteAttributeString("HorizontalAlignment", "Center");
                writer.WriteEndElement();
            }
            void Text(string value, bool heading = false, bool centered = false)
            {
                writer.WriteStartElement("Text"); writer.WriteAttributeString("Content", Data(value));
                writer.WriteAttributeString("FontSize", heading ? "17" : "14"); writer.WriteAttributeString("WrapText", "true");
                writer.WriteAttributeString("Foreground", heading ? "#343D4A" : "#606C7C");
                if (heading) writer.WriteAttributeString("FontWeight", "600");
                if (centered) writer.WriteAttributeString("HorizontalAlignment", "Center");
                writer.WriteAttributeString("Localize", "false"); writer.WriteEndElement();
            }
            void Button(string title, string token, bool enabled, string? icon = null, bool hideDisabled = false, bool compact = false)
            {
                string label = Data(title);
                writer.WriteStartElement("Button"); writer.WriteAttributeString("Content", label); writer.WriteAttributeString("Label", label);
                if (icon is not null) writer.WriteAttributeString("Icon", icon);
                writer.WriteAttributeString("FontSize", "14");
                writer.WriteAttributeString("MinHeight", "44"); writer.WriteAttributeString("WrapText", "true");
                writer.WriteAttributeString("CornerRadius", "10"); writer.WriteAttributeString("Background", "#F4F6FA");
                writer.WriteAttributeString("Foreground", compact ? "#343D4A" : "#0B5BCB");
                writer.WriteAttributeString("Border", "#DAE1EB"); writer.WriteAttributeString("BorderWidth", "1");
                if (compact)
                {
                    writer.WriteAttributeString("Width", "88"); writer.WriteAttributeString("VerticalAlignment", "Center");
                    writer.WriteAttributeString("TextAlignment", "Center");
                }
                writer.WriteAttributeString("Localize", "false"); writer.WriteAttributeString("Command", Command);
                writer.WriteAttributeString("Argument", token); writer.WriteAttributeString("Enabled", Data(enabled ? "true" : "false"));
                if (hideDisabled) writer.WriteAttributeString("IsVisible", Data(enabled ? "true" : "false"));
                writer.WriteEndElement();
            }
        }
        Document = new("#" + key, SidecarNxmlOperation.Page, "manager.nxml", new Dictionary<string, string> { ["manager.nxml"] = output.ToString() });
        Model = new ReadOnlyDictionary<string, string>(model);
        _ = PluginNxmlAssets.Create(Document.EntryPoint, Document.Files).Compile(model);
    }

    private static string StateLabel(string state) => state switch
    {
        "Loading" => "加载中",
        "Stopped" => "已停用",
        nameof(LoadState.Discovered) => "已发现",
        nameof(LoadState.Verifying) => "验证中",
        nameof(LoadState.Verified) => "已验证",
        nameof(LoadState.PreInitializing) => "预初始化中",
        nameof(LoadState.Negotiated) => "已协商",
        nameof(LoadState.Planned) => "已排入加载计划",
        nameof(LoadState.Initializing) => "初始化中",
        nameof(LoadState.Initialized) => "已初始化",
        nameof(LoadState.PostInitializing) => "后续初始化中",
        nameof(LoadState.Bound) => "已绑定",
        nameof(LoadState.Checking) => "检查中",
        nameof(LoadState.Checked) => "已检查",
        nameof(LoadState.Finalizing) => "完成加载中",
        nameof(LoadState.Prepared) => "已就绪",
        nameof(LoadState.Active) => "运行中",
        nameof(LoadState.Aborting) => "正在中止",
        nameof(LoadState.Failed) => "加载失败",
        nameof(LoadState.BlockedConflict) => "冲突阻止了加载",
        nameof(LoadState.Quiescing) => "正在等待任务结束",
        nameof(LoadState.Stopping) => "正在停用",
        nameof(LoadState.Unloaded) => "已卸载",
        nameof(LoadState.SessionLost) => "会话已断开",
        _ => state
    };
}
