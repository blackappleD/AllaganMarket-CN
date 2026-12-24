using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using AllaganMarket.Mediator;
using AllaganMarket.Models;
using AllaganMarket.Services;
using AllaganMarket.Services.Interfaces;

using DalaMock.Host.Mediator;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;

using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace AllaganMarket.Windows;

/// <summary>
/// Edits the per-retainer sale templates used by template listing and the automation flow.
/// </summary>
public sealed class RetainerSaleTemplateWindow : ExtendedWindow
{
    private const int MaxMarketSlots = 20;
    private const int MaxDropdownMatches = 100;
    private const float IconSize = 24;

    private readonly ICharacterMonitorService characterMonitorService;
    private readonly Configuration configuration;
    private readonly ExcelSheet<Item> itemSheet;
    private readonly ITextureProvider textureProvider;
    private List<MarketableItem>? marketableItems;
    private ulong selectedRetainerId;
    private string itemSearchText = string.Empty;

    public RetainerSaleTemplateWindow(
        MediatorService mediatorService,
        ImGuiService imGuiService,
        ICharacterMonitorService characterMonitorService,
        Configuration configuration,
        ExcelSheet<Item> itemSheet,
        ITextureProvider textureProvider)
        : base(mediatorService, imGuiService, "雇员销售模板##RetainerSaleTemplateWindow")
    {
        this.characterMonitorService = characterMonitorService;
        this.configuration = configuration;
        this.itemSheet = itemSheet;
        this.textureProvider = textureProvider;
        this.Size = new Vector2(640, 480);
        this.SizeCondition = ImGuiCond.FirstUseEver;
        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(520, 260),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
        this.MediatorService.Subscribe<OpenRetainerSaleTemplateMessage>(this, this.OnOpenTemplate);
    }

    private readonly record struct MarketableItem(uint ItemId, string Name, bool CanBeHq, int StackSize);

    public override void Draw()
    {
        this.DrawContents();
    }

    /// <summary>
    /// Draws the template editor inside another window (the main window's 销售模板 tab), editing the retainer in
    /// <paramref name="retainerId"/> independently of this window's own selection.
    /// </summary>
    public void DrawEditor(ref ulong retainerId)
    {
        var ownSelection = this.selectedRetainerId;
        this.selectedRetainerId = retainerId;
        try
        {
            this.DrawContents();
            retainerId = this.selectedRetainerId;
        }
        finally
        {
            this.selectedRetainerId = ownSelection;
        }
    }

    private void DrawContents()
    {
        var retainers = this.GetRetainers();
        if (retainers.Count == 0)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, "没有已记录的雇员；请先登录角色并打开一次传唤铃。");
            return;
        }

        if (retainers.All(retainer => retainer.CharacterId != this.selectedRetainerId))
        {
            this.selectedRetainerId = retainers[0].CharacterId;
        }

        var selectedRetainer = retainers.First(retainer => retainer.CharacterId == this.selectedRetainerId);
        ImGui.SetNextItemWidth(200 * ImGui.GetIO().FontGlobalScale);
        using (var combo = ImRaii.Combo("雇员##template-retainer", selectedRetainer.Name))
        {
            if (combo)
            {
                foreach (var retainer in retainers)
                {
                    var rowCount = this.configuration.GetRetainerSaleTemplate(retainer.CharacterId)?.Items.Count ?? 0;
                    var label = rowCount > 0 ? $"{retainer.Name}（{rowCount} 组）" : retainer.Name;
                    if (ImGui.Selectable($"{label}##template-retainer-{retainer.CharacterId}", retainer.CharacterId == this.selectedRetainerId))
                    {
                        this.selectedRetainerId = retainer.CharacterId;
                    }
                }
            }
        }

        var template = this.configuration.GetRetainerSaleTemplate(this.selectedRetainerId);
        ImGui.SameLine();
        var autoListing = template?.AutoListing ?? false;
        if (ImGui.Checkbox("自动化流程中自动上架##template-auto-listing", ref autoListing))
        {
            template ??= this.configuration.GetOrCreateRetainerSaleTemplate(this.selectedRetainerId);
            template.AutoListing = autoListing;
            this.configuration.IsDirty = true;
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("勾选后，执行自动化流程（雇员列表上的执行按钮或 IPC）时，会在该雇员压价完成后按本模板补齐上架。\n已在售的同物品、同品质、同数量的组会计入模板，只上架缺少的组。\n货源依次为：玩家背包 → 该雇员自己的背包 → 其他雇员的背包（会先打开那个雇员把物品取到玩家背包，再回到本雇员上架；\n只认得打开过一次的雇员背包，且需要玩家背包有空位）。");
        }

        ImGui.Separator();

        var rows = template?.Items ?? [];
        var rowCountTotal = rows.Count;
        int? insertAfter = null;
        int? removeAt = null;

        using (var table = ImRaii.Table(
                   "##template-items",
                   6,
                   ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingFixedFit,
                   new Vector2(0, -ImGui.GetFrameHeightWithSpacing() * 2)))
        {
            if (table)
            {
                var scale = ImGui.GetIO().FontGlobalScale;
                ImGui.TableSetupScrollFreeze(0, 1);
                ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, 24 * scale);
                ImGui.TableSetupColumn(string.Empty, ImGuiTableColumnFlags.WidthFixed, IconSize * scale);
                ImGui.TableSetupColumn("商品", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("HQ", ImGuiTableColumnFlags.WidthFixed, 30 * scale);
                ImGui.TableSetupColumn("单组数量", ImGuiTableColumnFlags.WidthFixed, 100 * scale);
                ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 120 * scale);
                ImGui.TableHeadersRow();

                for (var index = 0; index < rows.Count; index++)
                {
                    var row = rows[index];
                    using var id = ImRaii.PushId(index);
                    ImGui.TableNextRow();

                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    ImGui.Text((index + 1).ToString());

                    ImGui.TableNextColumn();
                    this.DrawItemIcon(row, scale);

                    ImGui.TableNextColumn();
                    this.DrawItemPicker(row);

                    ImGui.TableNextColumn();
                    var canBeHq = row.ItemId != 0 && (this.itemSheet.GetRowOrDefault(row.ItemId)?.CanBeHq ?? false);
                    using (ImRaii.Disabled(!canBeHq))
                    {
                        var isHq = row.IsHq && canBeHq;
                        if (ImGui.Checkbox("##hq", ref isHq))
                        {
                            row.IsHq = isHq;
                            this.configuration.IsDirty = true;
                        }
                    }

                    ImGui.TableNextColumn();
                    ImGui.SetNextItemWidth(-1);
                    var quantity = row.Quantity;
                    if (ImGui.InputInt("##quantity", ref quantity))
                    {
                        row.Quantity = Math.Clamp(quantity, 1, this.GetStackSize(row.ItemId));
                        this.configuration.IsDirty = true;
                    }

                    ImGui.TableNextColumn();
                    using (ImRaii.Disabled(rowCountTotal >= MaxMarketSlots))
                    {
                        if (ImGui.Button("增加一组"))
                        {
                            insertAfter = index;
                        }
                    }

                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    {
                        ImGui.SetTooltip(rowCountTotal >= MaxMarketSlots ? "已达到出售槽位上限 20 组。" : "在下方复制一行相同的商品和数量。");
                    }

                    ImGui.SameLine();
                    if (ImGui.Button("删除"))
                    {
                        removeAt = index;
                    }
                }
            }
        }

        if (insertAfter != null && template != null)
        {
            template.Items.Insert(insertAfter.Value + 1, template.Items[insertAfter.Value].Clone());
            this.configuration.IsDirty = true;
        }
        else if (removeAt != null && template != null)
        {
            template.Items.RemoveAt(removeAt.Value);
            this.configuration.IsDirty = true;
        }

        using (ImRaii.Disabled(rowCountTotal >= MaxMarketSlots))
        {
            if (ImGui.Button("添加商品##template-add"))
            {
                template ??= this.configuration.GetOrCreateRetainerSaleTemplate(this.selectedRetainerId);
                template.Items.Add(new RetainerSaleTemplateItem());
                this.configuration.IsDirty = true;
            }
        }

        ImGui.SameLine();
        var listedRows = rows.Count(row => row.ItemId != 0);
        ImGui.TextDisabled($"共 {listedRows} 组（出售槽位上限 {MaxMarketSlots}）");
        if (rows.Count > listedRows)
        {
            ImGui.SameLine();
            ImGui.TextColored(ImGuiColors.DalamudYellow, $"{rows.Count - listedRows} 行未选择商品，将被忽略");
        }
    }

    private void OnOpenTemplate(OpenRetainerSaleTemplateMessage message)
    {
        this.selectedRetainerId = message.RetainerId;
        this.IsOpen = true;
        this.BringToFront();
    }

    private List<Character> GetRetainers()
    {
        // A retainer picked elsewhere (e.g. the main window's character list) can belong to a character other than
        // the logged in one; list that character's retainers so the pick is kept.
        if (this.characterMonitorService.Characters.TryGetValue(this.selectedRetainerId, out var selected) &&
            selected.CharacterType == CharacterType.Retainer &&
            selected.OwnerId is { } ownerId)
        {
            return this.characterMonitorService.GetRetainers(ownerId)
                       .OrderBy(retainer => retainer.DisplayOrder)
                       .ToList();
        }

        var activeCharacter = this.characterMonitorService.ActiveCharacter;
        if (this.characterMonitorService.IsLoggedIn && activeCharacter != null)
        {
            return this.characterMonitorService.GetRetainers(activeCharacter.CharacterId)
                       .OrderBy(retainer => retainer.DisplayOrder)
                       .ToList();
        }

        return this.characterMonitorService.Characters.Values
                   .Where(character => character.CharacterType == CharacterType.Retainer)
                   .OrderBy(retainer => retainer.OwnerId)
                   .ThenBy(retainer => retainer.DisplayOrder)
                   .ToList();
    }

    private void DrawItemPicker(RetainerSaleTemplateItem row)
    {
        var label = row.ItemId == 0
            ? "选择商品…"
            : (this.itemSheet.GetRowOrDefault(row.ItemId)?.Name.ExtractText() ?? $"未知物品 {row.ItemId}");
        ImGui.SetNextItemWidth(-1);
        using var combo = ImRaii.Combo("##item", label, ImGuiComboFlags.HeightLargest);
        if (!combo)
        {
            return;
        }

        if (ImGui.IsWindowAppearing())
        {
            this.itemSearchText = string.Empty;
            ImGui.SetKeyboardFocusHere();
        }

        // Keep the search box pinned above its own scroll region so the
        // focused input (and the IME indicator) never scroll away.
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##item-search", "搜索物品……", ref this.itemSearchText, 64);
        ImGui.Separator();

        using var child = ImRaii.Child("##item-list", new Vector2(320 * ImGui.GetIO().FontGlobalScale, 260 * ImGui.GetIO().FontGlobalScale));
        var items = this.GetMarketableItems();
        var shown = 0;
        var matches = 0;
        foreach (var item in items)
        {
            if (this.itemSearchText.Length > 0 &&
                !item.Name.Contains(this.itemSearchText, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matches++;
            if (shown >= MaxDropdownMatches)
            {
                continue;
            }

            shown++;
            if (ImGui.Selectable($"{item.Name}##item-{item.ItemId}", item.ItemId == row.ItemId))
            {
                var wasEmpty = row.ItemId == 0;
                row.ItemId = item.ItemId;
                row.IsHq = row.IsHq && item.CanBeHq;
                row.Quantity = wasEmpty
                    ? Math.Min(item.StackSize, 99)
                    : Math.Clamp(row.Quantity, 1, item.StackSize);
                this.configuration.IsDirty = true;
                ImGui.CloseCurrentPopup();
            }
        }

        if (matches == 0)
        {
            ImGui.TextDisabled("没有匹配的物品。");
        }
        else if (matches > shown)
        {
            ImGui.TextDisabled($"仅显示前 {MaxDropdownMatches} 件，请输入名称缩小范围（共 {matches} 件）。");
        }
    }

    private void DrawItemIcon(RetainerSaleTemplateItem row, float scale)
    {
        if (row.ItemId == 0 || !this.itemSheet.TryGetRow(row.ItemId, out var itemRow))
        {
            return;
        }

        var icon = this.textureProvider.GetFromGameIcon(new GameIconLookup(itemRow.Icon, row.IsHq));
        ImGui.Image(icon.GetWrapOrEmpty().Handle, new Vector2(IconSize, IconSize) * scale);
    }

    private int GetStackSize(uint itemId)
    {
        if (itemId == 0)
        {
            return 9999;
        }

        return (int)Math.Max(1u, this.itemSheet.GetRowOrDefault(itemId)?.StackSize ?? 1);
    }

    /// <summary>
    /// Every item that can be sold on the market board, independent of what is in the bags or retainers.
    /// </summary>
    private List<MarketableItem> GetMarketableItems()
    {
        return this.marketableItems ??= this.itemSheet
            .Where(item => item.ItemSearchCategory.RowId != 0)
            .Select(item => new MarketableItem(
                item.RowId,
                item.Name.ExtractText(),
                item.CanBeHq,
                (int)Math.Max(1u, item.StackSize)))
            .Where(item => item.Name.Length > 0)
            .OrderBy(item => item.Name, StringComparer.Ordinal)
            .ToList();
    }
}
