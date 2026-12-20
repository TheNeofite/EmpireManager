using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using EmpireManager.Models;
using EmpireManager.Services;

namespace EmpireManager.UI;

/// <summary>
/// Main window of EmpireManager: a sidebar with the workflow (General), the three workflow
/// steps ("Preparation", "Stock Items", "Buy Items") and Debug. Theme controls live in the
/// sidebar footer.
/// </summary>
public class StockWindow : Window
{
    private enum Page
    {
        General,
        Preparation,
        Stock,
        Buy,
        Debug,
    }

    private const int MaxLogEntries = 100;

    private readonly AutoRetainerService _autoRetainerService;
    private readonly MannequinService _mannequinService;
    private readonly PreparationService _preparation;
    private readonly StockingService _stocking;
    private readonly BuyItemsService _buy;
    private readonly SelfTestService _selfTest;
    private readonly ShopAnalyzerService _shopAnalyzer;
    private readonly WorkflowService _workflow;

    private Page _page = Page.General;
    private Theme.Scope? _theme;

    // State of the UI
    private readonly List<string> _logMessages = new();
    private readonly object _logLock = new();
    private string _searchFilter = "";
    private int _lastLogCount;
    private bool? _npcSellEnabled;
    private long _npcSellCheckedAt;
    private SubmarineCharacter? _preparationExcludeSelected;
    private SubmarineCharacter? _stockExcludeSelected;
    private SubmarineCharacter? _buyExcludeSelected;
    private string _characterSearch = "";
    private string? _searchComboId;

    private static StockConfig Config => Plugin.Config.Stock;

    public StockWindow(
        AutoRetainerService autoRetainerService,
        MannequinService mannequinService,
        PreparationService preparation,
        StockingService stocking,
        BuyItemsService buy,
        SelfTestService selfTest,
        ShopAnalyzerService shopAnalyzer,
        WorkflowService workflow) : base("Empire Manager###EmpireManager", ImGuiWindowFlags.None)
    {
        _autoRetainerService = autoRetainerService;
        _mannequinService = mannequinService;
        _preparation = preparation;
        _stocking = stocking;
        _buy = buy;
        _selfTest = selfTest;
        _shopAnalyzer = shopAnalyzer;
        _workflow = workflow;

        Size = new Vector2(880, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(680, 460),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
        AllowBackgroundBlur = false;

        // Subscribe to events
        _mannequinService.OnLog += AddLog;
        _stocking.OnLog += AddLog;

        _preparation.OnLog += AddLog;
        _preparation.OnFinished += success => AddLog(success ? "Preparation finished." : "Preparation stopped.");
        _buy.OnLog += AddLog;
        _buy.OnFinished += success => AddLog(success ? "Buying finished." : "Buying stopped.");
        _workflow.OnLog += AddLog;
        _workflow.OnFinished += success => AddLog(success ? "Workflow finished." : "Workflow stopped.");
        _selfTest.OnLog += AddLog;
        _shopAnalyzer.OnLog += AddLog;
    }

    // The theme is pushed before the window is begun and popped after it is ended, so the
    // title bar and the window background use the palette as well.
    public override void PreDraw() => _theme = Theme.Apply();

    public override void PostDraw()
    {
        _theme?.Dispose();
        _theme = null;
    }

    public override void OnClose() => Plugin.SaveConfiguration();

    public override void Draw()
    {
        Theme.TitleBarAccent();
        DrawLayout();
    }

    // ================================================================================================
    // Layout
    // ================================================================================================

    private void DrawLayout()
    {
        var sidebarWidth = Theme.Px(200f);
        var region = ImGui.GetContentRegionAvail();

        // The panel is drawn on the window behind the child, so its rounded corners are not
        // cut off by the child window's clip rectangle.
        var panelMin = ImGui.GetCursorScreenPos();
        var panelMax = panelMin + new Vector2(sidebarWidth, region.Y);
        var rounding = Theme.Px(Theme.Radius.Md);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(panelMin, panelMax, Theme.U32(Theme.Sidebar), rounding);
        draw.AddRect(panelMin, panelMax, Theme.U32(Theme.Border), rounding, ImDrawFlags.None, Theme.Px(1f));

        using (Theme.PushPadding(Theme.Space.Sm))
        {
            ImGui.BeginChild("###sidebar", new Vector2(sidebarWidth, region.Y), false,
                ImGuiWindowFlags.AlwaysUseWindowPadding);
            try
            {
                DrawSidebar();
            }
            finally
            {
                ImGui.EndChild();
            }
        }

        ImGui.SameLine(0, Theme.Px(Theme.Space.Md));

        using (Theme.PushPadding(Theme.Space.Lg))
        {
            ImGui.BeginChild("###content", new Vector2(0, region.Y), false,
                ImGuiWindowFlags.AlwaysUseWindowPadding);
            try
            {
                DrawPage();
            }
            finally
            {
                ImGui.EndChild();
            }
        }
    }

    private void DrawSidebar()
    {
        ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Sm)));
        DrawBrand();
        ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Sm)));
        Theme.GradientDivider();

        var navWidth = ImGui.GetContentRegionAvail().X;
        if (Widgets.NavItem("###navGeneral", FontAwesomeIcon.Play, "General", _page == Page.General, navWidth))
            _page = Page.General;
        if (Widgets.NavItem("###navPreparation", FontAwesomeIcon.Warehouse, "Preparation", _page == Page.Preparation, navWidth))
            _page = Page.Preparation;
        if (Widgets.NavItem("###navStock", FontAwesomeIcon.Boxes, "Stock Items", _page == Page.Stock, navWidth))
            _page = Page.Stock;
        if (Widgets.NavItem("###navBuy", FontAwesomeIcon.ShoppingCart, "Buy Items", _page == Page.Buy, navWidth))
            _page = Page.Buy;
        if (Widgets.NavItem("###navDebug", FontAwesomeIcon.Bug, "Debug", _page == Page.Debug, navWidth))
            _page = Page.Debug;

        // Theme controls sit at the bottom of the sidebar.
        var bottomMargin = Theme.Px(Theme.Space.Lg);
        var footerHeight = Theme.Px(14f) + Theme.NavRowHeight
            + Theme.Px(Theme.Space.Md + Theme.Space.Sm) + bottomMargin;
        var footerSpace = ImGui.GetContentRegionAvail().Y - footerHeight;
        ImGui.Dummy(new Vector2(0, MathF.Max(Theme.Px(Theme.Space.Md), footerSpace)));

        DrawAccentSwatches();
        ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Sm)));

        var lightMode = Plugin.Config.LightMode;
        if (Widgets.NavItem("###lightTheme", lightMode ? FontAwesomeIcon.Moon : FontAwesomeIcon.Sun,
                lightMode ? "Dark Theme" : "Light Theme", lightMode, navWidth))
        {
            Plugin.Config.LightMode = !lightMode;
            Plugin.SaveConfiguration();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Switch between the dark and light interface.");
    }

    /// <summary>
    /// Draws the plugin icon centred at the top of the sidebar (glyph tile as fallback until
    /// the icon file exists) and the plugin name beneath it.
    /// </summary>
    private void DrawBrand()
    {
        var available = ImGui.GetContentRegionAvail().X;
        var size = MathF.Min(Theme.Px(56f), available);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (available - size) / 2f));

        var iconPath = Path.Combine(
            Plugin.PluginInterface.AssemblyLocation.DirectoryName!, "images", "icon.png");

        // GetFromFileAbsolute returns a shared texture; TryGetWrap keeps it valid for this frame.
        // Until the asynchronous load has finished, the glyph tile is drawn instead.
        if (File.Exists(iconPath) && Plugin.TextureProvider.GetFromFileAbsolute(iconPath)
                .TryGetWrap(out var texture, out _))
        {
            ImGui.Image(texture.Handle, new Vector2(size));
        }
        else
        {
            var min = ImGui.GetCursorScreenPos();
            var max = min + new Vector2(size);
            var rounding = Theme.Px(Theme.Radius.Lg);
            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(min, max, Theme.U32(Theme.Surface), rounding);
            draw.AddRect(min, max, Theme.U32(Theme.BorderStrong), rounding, ImDrawFlags.None, Theme.Px(1f));

            var iconFont = Plugin.PluginInterface.UiBuilder.FontIcon;
            var glyph = FontAwesomeIcon.SackDollar.ToIconString();
            using (ImRaii.PushFont(iconFont))
            {
                var fontSize = ImGui.GetFontSize() * 1.8f;
                var glyphSize = ImGui.CalcTextSize(glyph) * 1.8f;
                draw.AddText(iconFont, fontSize, (min + max) / 2f - glyphSize / 2f, Theme.U32(Theme.Accent), glyph);
            }

            ImGui.Dummy(new Vector2(size));
        }

        const string title = "Empire Manager";
        var titleSize = ImGui.CalcTextSize(title);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (ImGui.GetContentRegionAvail().X - titleSize.X) / 2f));
        ImGui.TextUnformatted(title);
    }

    /// <summary>A row of preset accent colours; clicking one recolours the whole interface.</summary>
    private static void DrawAccentSwatches()
    {
        var size = Theme.Px(14f);
        var gap = Theme.Px(Theme.Space.Xs);
        var total = Theme.AccentPresets.Length * size + (Theme.AccentPresets.Length - 1) * gap;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (ImGui.GetContentRegionAvail().X - total) / 2f));

        var dl = ImGui.GetWindowDrawList();
        for (var i = 0; i < Theme.AccentPresets.Length; i++)
        {
            var colour = Theme.AccentPresets[i];
            var pos = ImGui.GetCursorScreenPos();
            if (ImGui.InvisibleButton($"###accent{i}", new Vector2(size, size)))
            {
                Plugin.Config.AccentColor = colour;
                Plugin.SaveConfiguration();
            }

            var selected = Theme.SameColour(Plugin.Config.AccentColor, colour);
            var c = ImGui.IsItemHovered() ? Vector4.Lerp(colour, Vector4.One, 0.17f) : colour;
            dl.AddCircleFilled(pos + new Vector2(size / 2f), size / 2f, Theme.U32(c));
            if (selected)
                dl.AddCircle(pos + new Vector2(size / 2f), size / 2f + Theme.Px(2f), Theme.U32(Theme.Text), 0, Theme.Px(1.5f));

            if (i < Theme.AccentPresets.Length - 1) ImGui.SameLine(0, gap);
        }
    }

    private void DrawPage()
    {
        switch (_page)
        {
            case Page.General:
                DrawGeneralPage();
                break;
            case Page.Preparation:
                DrawPreparationPage();
                break;
            case Page.Stock:
                DrawStockPage();
                break;
            case Page.Buy:
                DrawBuyPage();
                break;
            case Page.Debug:
                DrawDebugPage();
                break;
        }
    }

    // ================================================================================================
    // General - whole workflow (steps 1 -> 2 -> 3)
    // ================================================================================================

    private void DrawGeneralPage()
    {
        Widgets.PageHeader(FontAwesomeIcon.Play, "General",
            "Runs the selected steps one after another: Preparation → Stock Items → Buy Items.");

        DrawWorkflowCard();
        DrawLogCard();
    }

    private void DrawWorkflowCard()
    {
        using (Widgets.Card("workflow"))
        {
            Widgets.SectionHeader(FontAwesomeIcon.Play, "Workflow");

            using (ImRaii.PushColor(ImGuiCol.Text, Theme.TextMuted))
            {
                ImGui.TextWrapped(
                    "Tick the steps to run and press Start. A failed or cancelled step stops the workflow.");
            }

            ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Xs)));

            var running = _workflow.IsRunning;
            var busy = running || _preparation.IsRunning || _preparation.IsReturningToMain
                       || _stocking.IsRunning || _buy.IsRunning;

            ImGui.BeginDisabled(busy);

            var runPrep = Plugin.Config.WorkflowRunPreparation;
            if (ImGui.Checkbox("Step 1 - Preparation", ref runPrep))
            {
                Plugin.Config.WorkflowRunPreparation = runPrep;
                Plugin.SaveConfiguration();
            }

            var runStock = Plugin.Config.WorkflowRunStock;
            if (ImGui.Checkbox("Step 2 - Stock Items", ref runStock))
            {
                Plugin.Config.WorkflowRunStock = runStock;
                Plugin.SaveConfiguration();
            }

            var runBuy = Plugin.Config.WorkflowRunBuy;
            if (ImGui.Checkbox("Step 3 - Buy Items", ref runBuy))
            {
                Plugin.Config.WorkflowRunBuy = runBuy;
                Plugin.SaveConfiguration();
            }

            ImGui.EndDisabled();

            ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Xs)));

            var anyStep = Plugin.Config.WorkflowRunPreparation || Plugin.Config.WorkflowRunStock || Plugin.Config.WorkflowRunBuy;
            var buttonWidth = Theme.Px(150f);

            ImGui.BeginDisabled(busy || !anyStep);
            if (ImGui.Button("Start workflow", new Vector2(buttonWidth, 0)))
            {
                _workflow.Start(Plugin.Config.WorkflowRunPreparation,
                    Plugin.Config.WorkflowRunStock, Plugin.Config.WorkflowRunBuy);
            }
            ImGui.EndDisabled();

            ImGui.SameLine();
            ImGui.BeginDisabled(!running);
            if (ImGui.Button("Stop workflow", new Vector2(buttonWidth, 0)))
                _workflow.Stop();
            ImGui.EndDisabled();

            ImGui.SameLine();
            if (running)
            {
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning))
                    ImGui.TextDisabled(_workflow.CurrentStep ?? "Running...");
            }
            else
            {
                ImGui.TextDisabled("Idle");
            }

            ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Xs)));
            var pendingBuy = _stocking.Plans.Count(p => !p.IsBought);
            ImGui.TextDisabled(
                $"{_stocking.Characters.Count} characters, {_stocking.Plans.Count} plan items, {pendingBuy} to buy");
        }
    }

    // ================================================================================================
    // Step 1 - Preparation (character loop)
    // ================================================================================================

    private void DrawPreparationPage()
    {
        Widgets.PageHeader(FontAwesomeIcon.Warehouse, "Preparation",
            "Step 1: log through every submarine character, enter the house and sell items at the NPC vendor.");

        DrawPreparationCard();
        DrawLogCard();
    }

    // ================================================================================================
    // Step 2 - Stock Items
    // ================================================================================================

    private void DrawStockPage()
    {
        Widgets.PageHeader(FontAwesomeIcon.Boxes, "Stock Items",
            "Step 2: sell equipment from your bags to the mannequins - one item per slot, leftovers go to the next mannequin.");

        DrawStockSettingsCard();
        DrawStockActionsCard();
        DrawPlanCard();
        DrawLogCard();
    }

    private void DrawPreparationCard()
    {
        using (Widgets.Card("stockPreparation"))
        {
            Widgets.SectionHeader(FontAwesomeIcon.Warehouse, "Preparation");

            using (ImRaii.PushColor(ImGuiCol.Text, Theme.TextMuted))
            {
                ImGui.TextWrapped(
                    "Logs through every submarine character and lets AutoRetainer enter the house " +
                    "and sell items at the NPC vendor. The characters must stand in front of the house.");
            }

            ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Xs)));

            // AutoRetainer's NPC sale option can't be set from outside - block until it is on.
            var npcSell = GetNpcSellEnabledCached();
            if (npcSell != true)
            {
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning))
                {
                    ImGui.TextWrapped(npcSell == false
                        ? "AutoRetainer's 'Enable selling items to housing NPC' option is off. " +
                          "Enable it in AutoRetainer → Settings → Inventory Cleanup → General Settings."
                        : "AutoRetainer is not available - its NPC sale option can't be checked.");
                }
                ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Xs)));
            }

            DrawPreparationCharacterFilters();

            var returnToMain = Plugin.Config.ReturnToMainAfterPreparation;
            if (ImGui.Checkbox("Return to main character when done", ref returnToMain))
            {
                Plugin.Config.ReturnToMainAfterPreparation = returnToMain;
                Plugin.SaveConfiguration();
            }

            ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Xs)));

            var running = _preparation.IsRunning;
            var buttonWidth = Theme.Px(150f);

            ImGui.BeginDisabled(running || _stocking.IsRunning || _buy.IsRunning || _workflow.IsRunning || npcSell != true);
            if (ImGui.Button("Run preparation", new Vector2(buttonWidth, 0)))
                _preparation.Start(Plugin.Config.ReturnToMainAfterPreparation);
            ImGui.EndDisabled();

            ImGui.SameLine();
            ImGui.BeginDisabled(!running);
            if (ImGui.Button("Stop preparation", new Vector2(buttonWidth, 0)))
                _preparation.Stop();
            ImGui.EndDisabled();

            if (running)
            {
                ImGui.SameLine();
                var total = Math.Max(1, _preparation.TotalCount);
                ImGui.ProgressBar((_preparation.CurrentIndex + 1f) / total, new Vector2(Theme.Px(160f), 0),
                    $"{_preparation.CurrentIndex + 1}/{_preparation.TotalCount}");
                ImGui.SameLine();
                ImGui.TextDisabled(_preparation.CurrentCharacter ?? "");
            }
        }
    }

    /// <summary>
    /// Main character and preparation exclusions side by side, each with its own content below:
    /// the relog button under the main picker, the chips under the skip picker. The run/stop
    /// buttons stay at the bottom of the card.
    /// </summary>
    private void DrawPreparationCharacterFilters()
    {
        ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Xs)));

        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var columnWidth = (ImGui.GetContentRegionAvail().X - spacing) / 2f;

        ImGui.BeginGroup();
        DrawMainCharacterSelector(columnWidth);
        DrawRelogToMainButton(columnWidth);
        ImGui.EndGroup();

        ImGui.SameLine();

        ImGui.BeginGroup();
        DrawExcludedCharacterSelector(columnWidth,
            ref _preparationExcludeSelected,
            Plugin.Config.PreparationExcludedCharacters ??= new List<string>(),
            "prepExclude",
            "Characters that are left out of the preparation, e.g. because they already sell items at a retainer.");
        DrawExcludedCharacterChips(
            Plugin.Config.PreparationExcludedCharacters ??= new List<string>(), "prepExclude", columnWidth);
        ImGui.EndGroup();
    }

    /// <summary>Manual way back to the main character, e.g. after stopping the preparation.</summary>
    private void DrawRelogToMainButton(float width)
    {
        // No extra spacing: the button should sit on the same line as the first skip chip.
        var returning = _preparation.IsReturningToMain;
        var mainCharacter = Plugin.Config.MainCharacter;
        ImGui.BeginDisabled(_preparation.IsRunning || _buy.IsRunning || _stocking.IsRunning || _workflow.IsRunning || returning || string.IsNullOrWhiteSpace(mainCharacter));
        if (ImGui.Button("Relog back to main", new Vector2(MathF.Min(width, Theme.Px(150f)), 0)))
            _preparation.ReturnToMain();
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(string.IsNullOrWhiteSpace(mainCharacter)
                ? "Select a main character first."
                : $"Logs back to the main character ({mainCharacter}).");

        if (returning)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("Switching...");
        }
    }

    /// <summary>
    /// Picker for the main character. It is excluded from the submarine/mannequin lists and is
    /// the target of "Relog back to main" - nothing is hardcoded.
    /// </summary>
    private void DrawMainCharacterSelector(float width)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Main character");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Excluded from the submarine/mannequin lists and the target of 'Relog back to main'.");

        var current = Plugin.Config.MainCharacter;
        var buttonWidth = ImGui.CalcTextSize("Clear").X + ImGui.GetStyle().FramePadding.X * 2f;
        ImGui.SetNextItemWidth(MathF.Max(Theme.Px(80f), width - buttonWidth - ImGui.GetStyle().ItemSpacing.X));
        const string comboId = "mainCharacter";
        if (ImGui.BeginCombo($"##{comboId}Combo", string.IsNullOrWhiteSpace(current) ? "Select a character..." : current))
        {
            var search = DrawComboSearch(comboId);

            // The full AutoRetainer list (main included) is only read while the combo is open.
            var characters = _autoRetainerService.GetAllCharacters();
            if (characters.Count == 0)
            {
                ImGui.TextDisabled("No AutoRetainer characters found.");
            }
            else
            {
                var shown = 0;
                foreach (var character in characters)
                {
                    var entry = $"{character.Name}@{character.World}";
                    if (!MatchesSearch(entry, search))
                        continue;

                    shown++;
                    if (ImGui.Selectable(entry, entry.Equals(current, StringComparison.OrdinalIgnoreCase)))
                    {
                        SetMainCharacter(entry);
                        ImGui.CloseCurrentPopup();
                    }
                }

                if (shown == 0)
                    ImGui.TextDisabled("No matches.");
            }
            ImGui.EndCombo();
        }
        else if (_searchComboId == comboId)
        {
            _searchComboId = null;
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(string.IsNullOrWhiteSpace(current));
        if (ImGui.Button("Clear##mainCharacter"))
            SetMainCharacter("");
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("No main character - every AutoRetainer character stays in the lists.");
    }

    private void SetMainCharacter(string nameWithWorld)
    {
        Plugin.Config.MainCharacter = nameWithWorld;
        Plugin.SaveConfiguration();
    }

    /// <summary>
    /// Character picker plus "Add" button for an exclusion list. The AutoRetainer list is only
    /// read while the combo is open - reading all characters is not cheap.
    /// </summary>
    private void DrawExcludedCharacterSelector(
        float width, ref SubmarineCharacter? selected, List<string> excluded, string id, string tooltip)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Skip characters");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"{tooltip} Matches Name@World.");

        var preview = selected == null
            ? "Select a character..."
            : $"{selected.Name}@{selected.World}";
        var buttonWidth = ImGui.CalcTextSize("Add").X + ImGui.GetStyle().FramePadding.X * 2f;
        ImGui.SetNextItemWidth(MathF.Max(Theme.Px(80f), width - buttonWidth - ImGui.GetStyle().ItemSpacing.X));
        if (ImGui.BeginCombo($"##{id}Combo", preview))
        {
            var search = DrawComboSearch(id);

            var characters = _autoRetainerService.GetSubmarineCharacters();
            if (characters.Count == 0)
            {
                ImGui.TextDisabled("No submarine characters found.");
            }
            else
            {
                var shown = 0;
                foreach (var character in characters)
                {
                    var entry = $"{character.Name}@{character.World}";
                    if (!MatchesSearch(entry, search))
                        continue;

                    shown++;
                    if (ImGui.Selectable(entry, selected?.CID == character.CID))
                    {
                        selected = character;
                        ImGui.CloseCurrentPopup();
                    }
                }

                if (shown == 0)
                    ImGui.TextDisabled("No matches.");
            }
            ImGui.EndCombo();
        }
        else if (_searchComboId == id)
        {
            _searchComboId = null;
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(selected == null);
        if (ImGui.Button($"Add##{id}"))
        {
            AddExcludedCharacter(excluded, $"{selected!.Name}@{selected.World}");
            selected = null;
        }
        ImGui.EndDisabled();
    }

    /// <summary>
    /// Search field inside a combo popup. The text is shared because only one popup is open at
    /// a time, and it is reset whenever a different combo is opened.
    /// </summary>
    private string DrawComboSearch(string id)
    {
        if (_searchComboId != id)
        {
            _characterSearch = "";
            _searchComboId = id;
            ImGui.SetKeyboardFocusHere();
        }

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint($"##{id}Search", "Search...", ref _characterSearch, 64);
        return _characterSearch;
    }

    private static bool MatchesSearch(string value, string search)
        => string.IsNullOrWhiteSpace(search)
           || value.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Draws the chips of an exclusion list; clicking one removes the entry.</summary>
    private static void DrawExcludedCharacterChips(List<string> excluded, string id, float? maxWidth = null)
    {
        var removeIndex = -1;
        var available = maxWidth ?? ImGui.GetContentRegionAvail().X;
        var lineWidth = 0f;

        for (var i = 0; i < excluded.Count; i++)
        {
            var label = $"{excluded[i]} ×";
            var width = ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2;
            if (lineWidth > 0 && lineWidth + width < available)
                ImGui.SameLine();
            else
                lineWidth = 0;

            if (ImGui.Button($"{label}##{id}{i}", new Vector2(width, 0)))
                removeIndex = i;
            lineWidth += width + ImGui.GetStyle().ItemSpacing.X;
        }

        if (removeIndex >= 0)
        {
            excluded.RemoveAt(removeIndex);
            Plugin.SaveConfiguration();
        }
    }

    private static void AddExcludedCharacter(List<string> list, string nameWithWorld)
    {
        if (list.Any(x => x.Equals(nameWithWorld, StringComparison.OrdinalIgnoreCase)))
            return;

        list.Add(nameWithWorld);
        Plugin.SaveConfiguration();
    }

    private void DrawStockSettingsCard()
    {
        using (Widgets.Card("stockSettings"))
        {
            Widgets.SectionHeader(FontAwesomeIcon.Cog, "Settings");

            using (Widgets.BeginSettingsTable("##stockSettingsTable"))
            {
                Widgets.Row("Gil offset",
                    "Minimum Gil kept on each character after the purchase.",
                    () =>
                    {
                        var value = (int)Config.GilOffset;
                        if (ImGui.InputInt("##gilOffset", ref value))
                        {
                            Config.GilOffset = (uint)Math.Max(0, value);
                            Plugin.SaveConfiguration();
                        }
                    }, 150);

                Widgets.Row("Travel reserve",
                    "Extra buffer for teleport costs: the asking price is Gil - offset - reserve, so at least the offset remains after travelling.",
                    () =>
                    {
                        var value = (int)Config.TravelReserve;
                        if (ImGui.InputInt("##travelReserve", ref value))
                        {
                            Config.TravelReserve = (uint)Math.Clamp(value, 0, 100_000);
                            Plugin.SaveConfiguration();
                        }
                    }, 150);

                var foundMannequins = _mannequinService.GetMannequinCount();
                Widgets.Row("Mannequins",
                    foundMannequins > 0
                        ? $"How many mannequins are stocked, in spatial order (X, then Z). {foundMannequins} found in this zone."
                        : "How many mannequins are stocked, in spatial order (X, then Z). Go to the apartment to detect them.",
                    () =>
                    {
                        var value = Config.MannequinCount;
                        if (ImGui.InputInt("##mannequins", ref value))
                        {
                            // Bounded by the mannequins actually present in the zone (when detected).
                            var limit = foundMannequins > 0 ? foundMannequins : int.MaxValue;
                            Config.MannequinCount = Math.Clamp(value, 1, limit);
                            Plugin.SaveConfiguration();
                        }
                    }, 150);

                Widgets.Row("Items per mannequin",
                    "Maximum number of items placed on one mannequin (1-10).",
                    () =>
                    {
                        var value = Config.ItemsPerMannequin;
                        if (ImGui.InputInt("##itemsPerMannequin", ref value))
                        {
                            Config.ItemsPerMannequin = Math.Clamp(value, 1, 10);
                            Plugin.SaveConfiguration();
                        }
                    }, 150);
            }

            ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Sm)));
            DrawExcludedCharacterSelector(ImGui.GetContentRegionAvail().X,
                ref _stockExcludeSelected,
                Plugin.Config.StockExcludedCharacters ??= new List<string>(),
                "stockExclude",
                "Characters that are left out of the stock plan.");
            DrawExcludedCharacterChips(
                Plugin.Config.StockExcludedCharacters ??= new List<string>(), "stockExclude");
        }
    }

    private void DrawStockActionsCard()
    {
        using (Widgets.Card("stockActions"))
        {
            Widgets.SectionHeader(FontAwesomeIcon.Play, "Actions");

            var queueRunning = _stocking.IsRunning;
            var busy = queueRunning || _preparation.IsRunning || _buy.IsRunning || _workflow.IsRunning;
            var buttonWidth = Theme.Px(150f);

            ImGui.BeginDisabled(busy);

            if (ImGui.Button("Scan characters", new Vector2(buttonWidth, 0)))
                _stocking.ScanCharacters();

            ImGui.SameLine();
            ImGui.BeginDisabled(_stocking.Characters.Count == 0);
            if (ImGui.Button("Create plan", new Vector2(buttonWidth, 0)))
                _stocking.CreatePlan();
            ImGui.EndDisabled();

            ImGui.SameLine();
            ImGui.BeginDisabled(_stocking.Plans.Count == 0);
            if (ImGui.Button("Start stocking", new Vector2(buttonWidth, 0)))
                _ = _stocking.StartAsync();
            ImGui.EndDisabled();

            ImGui.EndDisabled();

            ImGui.BeginDisabled(!queueRunning);
            if (ImGui.Button("Cancel", new Vector2(buttonWidth, 0)))
                _stocking.Cancel();
            ImGui.EndDisabled();

            ImGui.SameLine();
            ImGui.BeginDisabled(busy || _stocking.Plans.Count == 0);
            if (ImGui.Button("Clear plan", new Vector2(buttonWidth, 0)))
                _stocking.ClearPlan();
            ImGui.EndDisabled();

            ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Xs)));
            DrawStatusLine();
        }
    }

    private void DrawStatusLine()
    {
        var status = _stocking.Status;
        var (text, colour) = status switch
        {
            StockStatus.Idle => ("Idle", Theme.TextMuted),
            StockStatus.Scanning => ("Scanning characters...", Theme.Accent),
            StockStatus.Planning => ("Building plan...", Theme.Accent),
            StockStatus.Stocking => ($"Processing... {_stocking.CurrentProgress}/{_stocking.TotalProgress}", Theme.Warning),
            StockStatus.Completed => ("Completed", Theme.Success),
            StockStatus.Cancelled => ("Cancelled", Theme.Warning),
            StockStatus.Error => ("Error - see log", Theme.Danger),
            _ => (status.ToString(), Theme.TextMuted),
        };

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Status:");
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Text, colour))
            ImGui.TextUnformatted(text);

        ImGui.SameLine();
        ImGui.TextDisabled($"| {_stocking.Characters.Count} characters, {_stocking.Plans.Count} plan items");
    }

    private void DrawPlanCard()
    {
        using (Widgets.Card("stockPlan"))
        {
            Widgets.SectionHeader(FontAwesomeIcon.ListUl, "Stock plan");

            if (_stocking.Plans.Count == 0)
            {
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.TextMuted))
                    ImGui.TextWrapped("No plan yet. Scan characters and create a plan first.");
                return;
            }

            ImGui.SetNextItemWidth(260);
            ImGui.InputTextWithHint("##planFilter", "Filter by mannequin, slot or character...", ref _searchFilter, 100);

            using (Widgets.BeginSettingsTable("##planTable", 260))
            {
                foreach (var plan in _stocking.Plans)
                {
                    if (!MatchesFilter(plan))
                        continue;

                    Widgets.Row($"Mannequin {plan.MannequinIndex + 1} - {plan.SlotName}", null, () =>
                    {
                        var colour = plan.IsCompleted ? Theme.Success
                            : !string.IsNullOrEmpty(plan.Error) ? Theme.Danger
                            : Theme.TextMuted;

                        using (ImRaii.PushColor(ImGuiCol.Text, colour))
                        {
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted($"{plan.Character.Name} -> {plan.TargetPrice:N0} Gil");
                        }
                    }, 260);
                }
            }
        }
    }

    private bool MatchesFilter(StockPlan plan)
        => string.IsNullOrEmpty(_searchFilter)
           || plan.ToString().Contains(_searchFilter, StringComparison.OrdinalIgnoreCase)
           || (plan.ItemName?.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase) ?? false);

    private void DrawLogCard()
    {
        using (Widgets.Card("stockLog"))
        {
            Widgets.SectionHeader(FontAwesomeIcon.Terminal, "Log");

            string[] lines;
            lock (_logLock)
                lines = _logMessages.ToArray();

            var hasNewMessages = lines.Length != _lastLogCount;

            ImGui.BeginChild("###stockLogScroll", new Vector2(0, Theme.Px(150f)), false,
                ImGuiWindowFlags.AlwaysVerticalScrollbar);
            foreach (var line in lines)
            {
                var colour = line.Contains('✗') ? Theme.Danger
                    : line.Contains('✓') ? Theme.Success
                    : Theme.Text;
                using (ImRaii.PushColor(ImGuiCol.Text, colour))
                    ImGui.TextWrapped(line);
            }

            if (hasNewMessages)
                ImGui.SetScrollHereY(1f);
            ImGui.EndChild();

            _lastLogCount = lines.Length;

            if (ImGui.Button("Copy log"))
            {
                string[] copy;
                lock (_logLock)
                    copy = _logMessages.ToArray();
                ImGui.SetClipboardText(string.Join(Environment.NewLine, copy));
            }

            ImGui.SameLine();
            if (ImGui.Button("Clear log"))
            {
                lock (_logLock)
                    _logMessages.Clear();
            }
        }
    }

    // ================================================================================================
    // Step 3 - Buy Items
    // ================================================================================================

    private void DrawBuyPage()
    {
        Widgets.PageHeader(FontAwesomeIcon.ShoppingCart, "Buy Items",
            "Step 3: log to each planned character, travel to the apartment, buy the item from its mannequin and return to the FC house.");

        DrawBuyActionsCard();
        DrawBuyPlanCard();
        DrawBuyFilterCard();
        DrawLogCard();
    }

    private void DrawBuyActionsCard()
    {
        using (Widgets.Card("buyActions"))
        {
            Widgets.SectionHeader(FontAwesomeIcon.Play, "Actions");

            var running = _buy.IsRunning;
            var busy = running || _preparation.IsRunning || _preparation.IsReturningToMain || _stocking.IsRunning || _workflow.IsRunning;
            var pending = _stocking.Plans.Count(p => !p.IsBought);
            var buttonWidth = Theme.Px(150f);

            ImGui.BeginDisabled(busy || pending == 0);
            if (ImGui.Button("Start buying", new Vector2(buttonWidth, 0)))
                _buy.Start(_stocking.Plans);
            ImGui.EndDisabled();

            ImGui.SameLine();
            ImGui.BeginDisabled(!running);
            if (ImGui.Button("Stop buying", new Vector2(buttonWidth, 0)))
                _buy.Stop();
            ImGui.EndDisabled();

            if (running)
            {
                ImGui.SameLine();
                var total = Math.Max(1, _buy.TotalCount);
                ImGui.ProgressBar(_buy.CurrentIndex / (float)total, new Vector2(Theme.Px(160f), 0),
                    $"{_buy.CurrentIndex}/{_buy.TotalCount}");
                ImGui.SameLine();
                ImGui.TextDisabled(_buy.CurrentCharacter ?? "");
            }
            else if (pending == 0)
            {
                ImGui.SameLine();
                ImGui.TextDisabled(_stocking.Plans.Count == 0
                    ? "No plan - create one on the Stock Items page."
                    : "Everything bought.");
            }
        }
    }

    private void DrawBuyPlanCard()
    {
        using (Widgets.Card("buyPlan"))
        {
            Widgets.SectionHeader(FontAwesomeIcon.ListUl, "Buy plan");

            if (_stocking.Plans.Count == 0)
            {
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.TextMuted))
                    ImGui.TextWrapped("No plan yet. Create one on the Stock Items page first.");
                return;
            }

            ImGui.SetNextItemWidth(260);
            ImGui.InputTextWithHint("##buyPlanFilter", "Filter by mannequin, slot or character...", ref _searchFilter, 100);

            using (Widgets.BeginSettingsTable("##buyPlanTable", 260))
            {
                foreach (var plan in _stocking.Plans)
                {
                    if (!MatchesFilter(plan))
                        continue;

                    Widgets.Row($"Mannequin {plan.MannequinIndex + 1} - {plan.SlotName}", null, () =>
                    {
                        var colour = plan.IsBought ? Theme.Success
                            : !string.IsNullOrEmpty(plan.Error) ? Theme.Danger
                            : Theme.TextMuted;

                        using (ImRaii.PushColor(ImGuiCol.Text, colour))
                        {
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextUnformatted(
                                $"{plan.Character.Name}@{plan.Character.World} -> {plan.TargetPrice:N0} Gil" +
                                (plan.IsBought ? "  ✓ bought"
                                    : !string.IsNullOrEmpty(plan.Error) ? $"  ✗ {plan.Error}"
                                    : ""));
                        }
                    }, 260);
                }
            }
        }
    }

    private void DrawBuyFilterCard()
    {
        using (Widgets.Card("buyFilter"))
        {
            Widgets.SectionHeader(FontAwesomeIcon.Filter, "Skip characters");

            using (ImRaii.PushColor(ImGuiCol.Text, Theme.TextMuted))
            {
                ImGui.TextWrapped("Characters that are left out of the buy step.");
            }

            ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Xs)));
            DrawExcludedCharacterSelector(ImGui.GetContentRegionAvail().X,
                ref _buyExcludeSelected,
                Plugin.Config.BuyExcludedCharacters ??= new List<string>(),
                "buyExclude",
                "Characters that are left out of the buy step.");
            DrawExcludedCharacterChips(
                Plugin.Config.BuyExcludedCharacters ??= new List<string>(), "buyExclude");
        }
    }

    // ================================================================================================
    // Debug - dry run
    // ================================================================================================

    private void DrawDebugPage()
    {
        Widgets.PageHeader(FontAwesomeIcon.Bug, "Debug",
            "Runs every feature once in read-only mode (dry run) and reports what would happen - nothing is clicked, bought, sold or switched.");

        DrawDebugActionsCard();
        DrawDebugResultsCard();
        DrawLogCard();
    }

    private void DrawDebugActionsCard()
    {
        using (Widgets.Card("debugActions"))
        {
            Widgets.SectionHeader(FontAwesomeIcon.Play, "Dry run");

            var running = _selfTest.IsRunning;
            ImGui.BeginDisabled(running);
            if (ImGui.Button("Run dry run", new Vector2(Theme.Px(150f), 0)))
                _selfTest.Start(_stocking.Plans);
            ImGui.EndDisabled();

            ImGui.SameLine();
            ImGui.BeginDisabled(!running);
            if (ImGui.Button("Stop", new Vector2(Theme.Px(150f), 0)))
                _selfTest.Stop();
            ImGui.EndDisabled();

            ImGui.SameLine();
            ImGui.BeginDisabled(running);
            if (ImGui.Button("Clear results", new Vector2(Theme.Px(150f), 0)))
                _selfTest.ClearResults();
            ImGui.EndDisabled();

            if (running)
            {
                ImGui.SameLine();
                ImGui.TextDisabled("Running...");
            }

            ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Xs)));
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.TextMuted))
            {
                ImGui.TextWrapped(
                    "Checks config, game state, plugin IPC, AutoRetainer data, exclusion filters, " +
                    "mannequin objects, open addons and the current plan. Existing windows are " +
                    "read, never clicked.");
            }

            ImGui.Separator();
            Widgets.SectionHeader(FontAwesomeIcon.MousePointer, "Purchase window analyzer");

            var analyzing = _shopAnalyzer.IsRunning;
            ImGui.BeginDisabled(analyzing);
            if (ImGui.Button("Start analyzer", new Vector2(Theme.Px(150f), 0)))
                _shopAnalyzer.Start();
            ImGui.EndDisabled();

            ImGui.SameLine();
            ImGui.BeginDisabled(!analyzing);
            if (ImGui.Button("Stop analyzer", new Vector2(Theme.Px(150f), 0)))
                _shopAnalyzer.Stop();
            ImGui.EndDisabled();

            if (analyzing)
            {
                ImGui.SameLine();
                ImGui.TextDisabled("Recording...");
            }

            ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Xs)));
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.TextMuted))
            {
                ImGui.TextWrapped(
                    "Read-only: while MerchantShop is open it logs every change of the hovered node, " +
                    "the checkbox rows, the texts and the addon values. Open the mannequin shop and " +
                    "hover the rows one by one - the log below shows which row shows which item.");
            }
        }
    }

    private void DrawDebugResultsCard()
    {
        using (Widgets.Card("debugResults"))
        {
            Widgets.SectionHeader(FontAwesomeIcon.ListUl, "Results");

            var results = _selfTest.GetResults();
            if (results.Count == 0)
            {
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.TextMuted))
                    ImGui.TextWrapped("No results yet. Start a dry run.");
                return;
            }

            var passed = results.Count(r => r.Status == SelfTestStatus.Passed);
            var warnings = results.Count(r => r.Status == SelfTestStatus.Warning);
            var failed = results.Count(r => r.Status == SelfTestStatus.Failed);
            ImGui.TextDisabled($"{passed} passed, {warnings} warnings, {failed} failed");

            ImGui.BeginChild("##debugResultsScroll", new Vector2(0, Theme.Px(320f)), false,
                ImGuiWindowFlags.AlwaysVerticalScrollbar);
            foreach (var result in results)
            {
                var colour = result.Status switch
                {
                    SelfTestStatus.Passed => Theme.Success,
                    SelfTestStatus.Warning => Theme.Warning,
                    SelfTestStatus.Failed => Theme.Danger,
                    SelfTestStatus.Skipped => Theme.TextFaint,
                    _ => Theme.TextMuted,
                };

                using (ImRaii.PushColor(ImGuiCol.Text, colour))
                    ImGui.TextWrapped($"{result.Symbol} [{result.Area}] {result.Test}: {result.Message}");
            }
            ImGui.EndChild();
        }
    }

    // ================================================================================================
    // Helpers
    // ================================================================================================

    /// <summary>
    /// Reads AutoRetainer's NPC sale option at most once every two seconds (IPC is not free).
    /// Returns null when AutoRetainer can't answer.
    /// </summary>
    private bool? GetNpcSellEnabledCached()
    {
        if (Environment.TickCount64 - _npcSellCheckedAt > 2000)
        {
            _npcSellEnabled = _autoRetainerService.GetNpcSellEnabled();
            _npcSellCheckedAt = Environment.TickCount64;
        }
        return _npcSellEnabled;
    }

    private void AddLog(string message)
    {
        lock (_logLock)
        {
            _logMessages.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
            if (_logMessages.Count > MaxLogEntries)
                _logMessages.RemoveAt(0);
        }
    }
}
