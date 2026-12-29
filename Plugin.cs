using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Interface.Utility;
using Dalamud.Plugin;
using ECommons;
using ECommons.Automation.UIInput;
using ECommons.DalamudServices;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace DyeSearch;

public sealed unsafe class Plugin : IDalamudPlugin
{
    private const string DyeAddonName = "ColorantColoring";
    private const float WindowWidth = 350f;
    private const float Gap = 6f;
    private const int SelectionTimeoutMs = 6000;
    private const int CurrentCategoryColorIndexOffset = 1;

    private static readonly TimeSpan InitialSelectionDelay = TimeSpan.FromMilliseconds(30);
    private static readonly TimeSpan UiPollDelay = TimeSpan.FromMilliseconds(90);
    private static readonly TimeSpan CategorySettleDelay = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan ColorClickDelay = TimeSpan.FromMilliseconds(60);

    private readonly List<DyeEntry> dyes = [];
    private readonly List<byte> shadeOrder = [];
    private readonly Dictionary<byte, List<DyeEntry>> dyesByShade = [];

    private readonly List<DyeEntry> filteredDyes = [];
    private string? lastSearch;
    private string search = string.Empty;
    private string selectionStatus = string.Empty;
    private int selectionGeneration;
    private bool dyePanelVisible;
    private nint dyePanelAddress;
    private int? pendingColorClick;

    public Plugin(IDalamudPluginInterface pluginInterface)
    {
        ECommonsMain.Init(pluginInterface, this);
        LoadDyes();
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PreReceiveEvent, DyeAddonName, OnDyeEvent);
        Svc.PluginInterface.UiBuilder.Draw += Draw;
    }

    public void Dispose()
    {
        selectionGeneration++;
        Svc.AddonLifecycle.UnregisterListener(AddonEvent.PreReceiveEvent, DyeAddonName, OnDyeEvent);
        Svc.PluginInterface.UiBuilder.Draw -= Draw;
        ECommonsMain.Dispose();
    }

    private void LoadDyes()
    {
        dyes.Clear();
        shadeOrder.Clear();
        dyesByShade.Clear();

        var sheet = Svc.Data.GetExcelSheet<Stain>();
        foreach (var stain in sheet)
        {
            if (stain.RowId == 0 || stain.RowId > byte.MaxValue)
                continue;

            var name = stain.Name.ToString();
            if (string.IsNullOrWhiteSpace(name))
                continue;

            dyes.Add(new DyeEntry(
                (byte)stain.RowId,
                name,
                ToImGuiColor(stain.Color),
                (byte)stain.Shade,
                (byte)stain.SubOrder));
        }

        dyes.Sort(static (a, b) => a.StainId.CompareTo(b.StainId));

        foreach (var group in dyes
                     .GroupBy(x => x.Shade)
                     .OrderBy(x => x.Key))
        {
            shadeOrder.Add(group.Key);
            dyesByShade[group.Key] = group
                .OrderBy(x => x.SubOrder)
                .ThenBy(x => x.StainId)
                .ToList();
        }
    }

    private void Draw()
    {
        var addon = Svc.GameGui.GetAddonByName(DyeAddonName);
        if (addon.IsNull || !addon.IsReady || !addon.IsVisible)
        {
            if (dyePanelVisible)
            {
                dyePanelVisible = false;
                dyePanelAddress = 0;
                selectionGeneration++;
            }

            return;
        }

        if (!dyePanelVisible || dyePanelAddress != addon.Address)
        {
            dyePanelVisible = true;
            dyePanelAddress = addon.Address;
            search = string.Empty;
            lastSearch = null;
            selectionStatus = string.Empty;
            selectionGeneration++;
        }

        var viewport = ImGui.GetMainViewport();
        var viewportPos = viewport.Pos;
        var viewportSize = viewport.Size;

        var height = Math.Clamp(
            addon.ScaledHeight,
            300f,
            Math.Max(300f, viewportSize.Y - 20f));

        var x = addon.X + addon.ScaledWidth + Gap;
        if (x + WindowWidth > viewportPos.X + viewportSize.X)
            x = addon.X - WindowWidth - Gap;

        x = Math.Clamp(
            x,
            viewportPos.X,
            Math.Max(viewportPos.X, viewportPos.X + viewportSize.X - WindowWidth));

        var y = Math.Clamp(
            (float)addon.Y,
            viewportPos.Y,
            Math.Max(viewportPos.Y, viewportPos.Y + viewportSize.Y - height));

        ImGui.SetNextWindowPos(new Vector2(x, y), ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(WindowWidth, height), ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(0.96f);

        const ImGuiWindowFlags flags =
            ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoResize |
            ImGuiWindowFlags.NoCollapse |
            ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.NoDocking |
            ImGuiWindowFlags.NoFocusOnAppearing;

        if (!ImGui.Begin("染剂搜索##DyeSearchDock", flags))
        {
            ImGui.End();
            return;
        }

        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint(
            "##DyeSearchInput",
            "搜索染剂名称或染色ID",
            ref search,
            128);

        if (!string.IsNullOrEmpty(selectionStatus))
            ImGui.TextDisabled(selectionStatus);

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var filterChanged = search != lastSearch;
        if (filterChanged)
        {
            lastSearch = search;
            var filter = search.Trim();
            filteredDyes.Clear();
            foreach (var dye in dyes)
            {
                if (Matches(dye, filter))
                    filteredDyes.Add(dye);
            }
        }

        if (ImGui.BeginChild("##DyeSearchList", Vector2.Zero, false))
        {
            if (filterChanged)
                ImGui.SetScrollY(0f);

            var selectedStain = GetSelectedStain();
            ImGuiClip.ClippedDraw(filteredDyes, dye => DrawDye(dye, selectedStain), 1, -1f);
        }

        ImGui.EndChild();
        ImGui.End();
    }

    private void DrawDye(DyeEntry dye, byte selectedStain)
    {
        ImGui.PushID(dye.StainId);

        ImGui.ColorButton(
            "##color",
            dye.Color,
            ImGuiColorEditFlags.NoTooltip,
            new Vector2(28f, 28f));

        ImGui.SameLine();

        var selected = selectedStain == dye.StainId;

        if (ImGui.Selectable(
                dye.Label,
                selected,
                ImGuiSelectableFlags.None,
                new Vector2(0f, 28f)))
        {
            QueueSelectStain(dye);
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            ImGui.Text($"Stain ID: {dye.StainId}");
            ImGui.Text($"RGB: #{dye.Rgb:X6}");
            ImGui.Text($"Shade: {dye.Shade}");
            ImGui.Text($"SubOrder: {dye.SubOrder}");
            ImGui.EndTooltip();
        }

        ImGui.PopID();
    }

    private static bool Matches(DyeEntry dye, string filter)
    {
        if (filter.Length == 0)
            return true;

        if (dye.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            return true;

        return dye.StainId
            .ToString()
            .Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private static unsafe byte GetSelectedStain()
    {
        var agent = AgentColorant.Instance();
        return agent == null ? (byte)0 : agent->CharaView.SelectedStain0;
    }

    private void QueueSelectStain(DyeEntry dye)
    {
        var generation = ++selectionGeneration;

        if (GetSelectedStain() == dye.StainId)
        {
            selectionStatus = $"已选择 {dye.Name}";
            return;
        }

        selectionStatus = $"正在定位 {dye.Name}";
        var deadline = Environment.TickCount64 + SelectionTimeoutMs;

        Schedule(
            () => TrySelectCategory(dye, generation, deadline),
            InitialSelectionDelay);
    }

    private void TrySelectCategory(DyeEntry dye, int generation, long deadline)
    {
        if (!IsSelectionActive(generation))
            return;

        if (HasTimedOut(deadline))
        {
            selectionStatus = $"选择失败：定位 {dye.Name} 超时";
            return;
        }

        var addon = GetDyeAddon();
        if (addon == null)
            return;

        var categoryIndex = shadeOrder.IndexOf(dye.Shade);
        if (categoryIndex < 0)
        {
            selectionStatus = $"无法确定 {dye.Name} 的颜色分类";
            return;
        }

        var categoryButton = FindPalette(addon, categoryIndex, out _);
        if (categoryButton == null)
        {
            Retry(
                () => TrySelectCategory(dye, generation, deadline),
                "等待识别染色面板的分类和颜色列表");
            return;
        }

        if (!categoryButton->AtkComponentButton.IsEnabled)
        {
            Retry(
                () => TrySelectCategory(dye, generation, deadline),
                "等待颜色分类按钮可用");
            return;
        }

        if (categoryButton->IsSelected)
        {
            // 目标颜色已经位于当前分类时，不触发分类切换。
            // 仅 Shade == 2 的同分类选择补上 1 格。
            // 其他 Shade 和跨分类路径保留 v0.7 的索引。
            // 偏移随本次选择传递，刷新和重试时也使用同一个索引基准。
            var colorIndexOffset = dye.Shade == 2 ? CurrentCategoryColorIndexOffset : 0;
            selectionStatus = $"当前分类已就绪，正在定位 {dye.Name}";
            Schedule(
                () => WaitForColorGrid(
                    dye, generation, deadline, null, colorIndexOffset),
                UiPollDelay);
            return;
        }

        categoryButton->ClickRadioButton(addon);
        addon->Focus();
        selectionStatus = $"正在切换 {dye.Name} 所属分类";

        // 分类按钮的选中状态通常先变化，颜色网格随后才会重建。
        // 这里先等待分类本身真正进入选中状态。
        Schedule(
            () => WaitForCategorySelected(dye, generation, deadline, categoryIndex),
            UiPollDelay);
    }

    private void WaitForCategorySelected(
        DyeEntry dye,
        int generation,
        long deadline,
        int categoryIndex)
    {
        if (!IsSelectionActive(generation))
            return;

        if (HasTimedOut(deadline))
        {
            selectionStatus = $"选择失败：切换 {dye.Name} 所属分类超时";
            return;
        }

        var addon = GetDyeAddon();
        if (addon == null)
            return;

        var categoryButton = FindPalette(addon, categoryIndex, out _);
        if (categoryButton == null || !categoryButton->IsSelected)
        {
            Retry(
                () => WaitForCategorySelected(dye, generation, deadline, categoryIndex),
                "等待分类切换完成");
            return;
        }

        selectionStatus = "分类已切换，等待颜色面板刷新";

        // 使用真实时间等待，避免高帧率下两三个 tick 只有十几毫秒。
        Schedule(
            () => WaitForColorGrid(dye, generation, deadline, null, 0),
            CategorySettleDelay);
    }

    private void WaitForColorGrid(
        DyeEntry dye,
        int generation,
        long deadline,
        NativeList? previousSample,
        int colorIndexOffset)
    {
        if (!IsSelectionActive(generation))
            return;

        if (HasTimedOut(deadline))
        {
            selectionStatus = $"选择失败：等待 {dye.Name} 的颜色列表超时";
            return;
        }

        var addon = GetDyeAddon();
        if (addon == null)
            return;

        if (!TryGetColorIndex(dye, colorIndexOffset, out var colorIndex))
        {
            selectionStatus = $"无法确定 {dye.Name} 在分类中的位置";
            return;
        }

        var colorList = FindColorList(addon, dye.Shade);
        if (colorList == null)
        {
            Retry(
                () => WaitForColorGrid(dye, generation, deadline, null, colorIndexOffset),
                "等待目标分类的颜色列表");
            return;
        }

        var info = colorList.Value;
        if (info != previousSample)
        {
            Retry(
                () => WaitForColorGrid(dye, generation, deadline, info, colorIndexOffset),
                $"颜色列表正在稳定 {dye.Name}");
            return;
        }

        // 先识别网格再校验索引，避免越界时误选另一个较长的列表。
        if (colorIndex < 0 || colorIndex >= info.Grid.ListLength)
        {
            selectionStatus = $"无法选择 {dye.Name}：索引 {colorIndex} 超出列表范围（共 {info.Grid.ListLength} 项）";
            return;
        }

        // 本次采样和 SelectItem 在同一个回调内完成，无需再次遍历节点。
        var list = (AtkComponentList*)info.Grid.ListAddress;
        if (list->GetItemDisabledState(colorIndex))
        {
            selectionStatus = $"目标颜色当前不可选择 {dye.Name}";
            return;
        }

        // 先移动高亮，给原生面板时间更新预览。
        list->SelectItem(colorIndex, dispatchEvent: true);

        selectionStatus = $"已定位 {dye.Name}";

        Schedule(
            () => DispatchTargetColorClick(
                dye,
                generation,
                deadline,
                colorIndex,
                colorIndexOffset,
                info.Grid),
            ColorClickDelay);
    }

    private void DispatchTargetColorClick(
        DyeEntry dye,
        int generation,
        long deadline,
        int colorIndex,
        int colorIndexOffset,
        GridIdentity expected)
    {
        if (!IsSelectionActive(generation))
            return;

        if (HasTimedOut(deadline))
        {
            selectionStatus = $"选择失败：触发 {dye.Name} 点击超时";
            return;
        }

        var addon = GetDyeAddon();
        if (addon == null)
            return;

        // 原生选择已生效时，不再对同一颜色派发点击。
        if (GetSelectedStain() == dye.StainId)
        {
            selectionStatus = $"已选择 {dye.Name}";
            return;
        }

        var colorList = FindColorList(addon, dye.Shade);
        // SelectItem 会更新选中项，派发前只比较网格身份和长度。
        if (colorList == null || colorList.Value.Grid != expected)
        {
            selectionStatus = $"颜色列表发生变化，重新定位 {dye.Name}";
            Schedule(
                () => WaitForColorGrid(dye, generation, deadline, null, colorIndexOffset),
                UiPollDelay);
            return;
        }

        var info = colorList.Value;
        var list = (AtkComponentList*)info.Grid.ListAddress;
        if (list == null || list->ListLength <= colorIndex)
        {
            selectionStatus = $"等待 {dye.Name} 对应的列表项目";
            Schedule(
                () => WaitForColorGrid(dye, generation, deadline, null, colorIndexOffset),
                UiPollDelay);
            return;
        }

        if (list->GetItemDisabledState(colorIndex))
        {
            selectionStatus = $"目标颜色当前不可选择 {dye.Name}";
            return;
        }

        // 如果短暂刷新让 SelectItem 的高亮丢失，再同步一次索引。
        // 不需要再次派发 ListItemSelect，因为真正的业务回调来自下方 ListItemClick。
        if (list->SelectedItemIndex != colorIndex)
            list->SelectItem(colorIndex, dispatchEvent: false);

        // 让列表构造完整事件数据，仅在本次同步派发期间指定鼠标按键。
        pendingColorClick = colorIndex;
        try
        {
            list->DispatchItemEvent(colorIndex, AtkEventType.ListItemClick);
        }
        finally
        {
            pendingColorClick = null;
        }

        selectionStatus = $"已选择 {dye.Name}";
    }

    private void OnDyeEvent(AddonEvent _, AddonArgs args)
    {
        if (pendingColorClick is not int index || args is not AddonReceiveEventArgs evt ||
            evt.Addon.Address != dyePanelAddress || (AtkEventType)evt.AtkEventType != AtkEventType.ListItemClick)
            return;

        var data = (AtkEventData*)evt.AtkEventData;
        if (data == null || data->ListItemData.SelectedIndex != index)
            return;

        pendingColorClick = null;
        data->ListItemData.MouseButtonId = 0; // 左键
        data->ListItemData.MouseModifier = default;
    }

    private bool TryGetColorIndex(DyeEntry dye, int colorIndexOffset, out int colorIndex)
    {
        colorIndex = -1;

        if (!dyesByShade.TryGetValue(dye.Shade, out var shadeDyes))
            return false;

        var orderedIndex = shadeDyes.FindIndex(x => x.StainId == dye.StainId);
        if (orderedIndex < 0)
            return false;

        colorIndex = orderedIndex + colorIndexOffset;
        return true;
    }

    private bool IsSelectionActive(int generation)
        => generation == selectionGeneration;

    private static bool HasTimedOut(long deadline)
        => Environment.TickCount64 >= deadline;

    private void Retry(System.Action action, string status)
    {
        selectionStatus = status;
        Schedule(action, UiPollDelay);
    }

    private static void Schedule(System.Action action, TimeSpan delay)
    {
        _ = Svc.Framework.RunOnTick(action, delay: delay);
    }

    private AtkUnitBase* GetDyeAddon()
    {
        var addon = Svc.GameGui.GetAddonByName(DyeAddonName);
        if (addon.IsNull || !addon.IsReady || !addon.IsVisible)
            return null;

        return addon.Address == dyePanelAddress ? (AtkUnitBase*)addon.Address : null;
    }

    // 本机 ULD：容器 22 下是分类组 25（RadioButton 26..33）和 List 34。
    // 按父节点关系识别整组，仅用组内 NodeId 顺序映射分类，允许插入其他节点。
    // 只检查面板主 ULD，不进入下拉框、列表渲染器等内部组件。
    private AtkComponentRadioButton* FindPalette(
        AtkUnitBase* addon, int categoryIndex, out AtkComponentList* grid)
    {
        grid = null;
        var count = shadeOrder.Count;
        var manager = &addon->UldManager;
        if (categoryIndex < 0 || categoryIndex >= count || manager->NodeList == null)
            return null;

        AtkComponentRadioButton* match = null;
        for (var i = 0; i < manager->NodeListCount; i++)
        {
            var node = manager->NodeList[i];
            var component = VisibleComponent(node, ComponentType.List);
            if (component == null || node->ParentNode == null)
                continue;

            var button = MatchCategoryGroup(addon, node, count, categoryIndex);
            if (button == null)
                continue;

            // 存在多个符合结构的列表时，不按遍历顺序猜选。
            if (match != null)
            {
                grid = null;
                return null;
            }

            match = button;
            grid = (AtkComponentList*)component;
        }

        return match;
    }

    private static AtkComponentRadioButton* MatchCategoryGroup(
        AtkUnitBase* addon, AtkResNode* listNode, int count, int categoryIndex)
    {
        // count 由 byte 类型的 Shade 分组得到，上限 256。
        Span<(uint Id, nint Address)> buttons = stackalloc (uint, nint)[count];
        var manager = &addon->UldManager;
        AtkResNode* group = null;
        var found = 0;
        for (var i = 0; i < manager->NodeListCount; i++)
        {
            var node = manager->NodeList[i];
            if (node == null || node->ParentNode == null || node->ParentNode->ParentNode != listNode->ParentNode)
                continue;

            var component = VisibleComponent(node, ComponentType.RadioButton);
            if (component == null)
                continue;

            // 必须是同一组的完整分类，不能混入其他单选按钮。
            if (found == count || (group != null && node->ParentNode != group))
                return null;

            group = node->ParentNode;
            buttons[found++] = (node->NodeId, (nint)component);
        }

        if (found != count)
            return null;

        buttons.Sort();
        for (var i = 1; i < count; i++)
        {
            if (buttons[i - 1].Id == buttons[i].Id)
                return null;
        }

        return (AtkComponentRadioButton*)buttons[categoryIndex].Address;
    }

    private static AtkComponentBase* VisibleComponent(AtkResNode* node, ComponentType type)
    {
        if (node == null || node->GetNodeType() != NodeType.Component || !node->IsVisible())
            return null;

        var component = node->GetComponent();
        return component != null && component->GetComponentType() == type ? component : null;
    }

    private NativeList? FindColorList(AtkUnitBase* addon, byte shade)
    {
        var button = FindPalette(addon, shadeOrder.IndexOf(shade), out var list);
        if (button == null || !button->IsSelected || list == null || list->ListLength <= 0)
            return null;

        var grid = new GridIdentity((nint)list, (nint)button, list->ListLength);
        return new NativeList(grid, list->SelectedItemIndex);
    }

    private static Vector4 ToImGuiColor(uint rgb)
    {
        var r = ((rgb >> 16) & 0xFF) / 255f;
        var g = ((rgb >> 8) & 0xFF) / 255f;
        var b = (rgb & 0xFF) / 255f;
        return new Vector4(r, g, b, 1f);
    }

    private readonly record struct DyeEntry(
        byte StainId,
        string Name,
        Vector4 Color,
        byte Shade,
        byte SubOrder)
    {
        public string Label { get; } = $"{Name}  [{StainId}]";

        public uint Rgb =>
            ((uint)Math.Round(Color.X * 255f) << 16) |
            ((uint)Math.Round(Color.Y * 255f) << 8) |
            (uint)Math.Round(Color.Z * 255f);
    }

    private readonly record struct GridIdentity(nint ListAddress, nint CategoryAddress, int ListLength);

    private readonly record struct NativeList(GridIdentity Grid, int SelectedItemIndex);
}
