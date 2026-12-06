using System.Globalization;

namespace AgyClip.Services;

/// <summary>
/// Single Source of Truth for bilingual (zh-CN / en-US) UI copy across XAML and C#.
/// Every key defines both Chinese and English together so translations can never drift.
/// </summary>
public static class AppLocalization
{
    public const string ZhCn = "zh-CN";
    public const string EnUs = "en-US";

    private static string _currentLanguage = ZhCn;

    public static string CurrentLanguage => _currentLanguage;
    public static bool IsEnglish => string.Equals(_currentLanguage, EnUs, StringComparison.OrdinalIgnoreCase);

    public static event EventHandler<string>? LanguageChanged;

    private static readonly Dictionary<string, (string Zh, string En)> Entries = new(StringComparer.Ordinal)
    {
        // Global / Common
        ["Str_GlobalScope"] = ("全局通用", "Global"),
        ["Str_Cancel"] = ("取消", "Cancel"),
        ["Str_Save"] = ("保存", "Save"),
        ["Str_Close"] = ("关闭", "Close"),
        ["Str_Delete"] = ("删除", "Delete"),
        ["Str_Edit"] = ("编辑...", "Edit..."),
        ["Str_PromptTitle"] = ("提示", "Notice"),
        ["Str_ErrorTitle"] = ("错误", "Error"),

        // Standard Panel
        ["Str_SwitchAppTooltip"] = ("切换软件", "Switch App"),
        ["Str_UnpinWindowsTooltip"] = ("取消窗口置顶", "Unpin Windows"),
        ["Str_ModeHorizontal"] = ("横向工具条", "Horizontal Bar"),
        ["Str_ModeVertical"] = ("纵向工具条", "Vertical Bar"),
        ["Str_ModeStandard"] = ("完整面板", "Standard Panel"),
        ["Str_Settings"] = ("偏好设置", "Preferences"),
        ["Str_HideToTray"] = ("隐藏到托盘", "Hide to Tray"),
        ["Str_SaveClipBtn"] = ("＋ 存入当前剪贴板", "+ Save Clipboard"),
        ["Str_SaveClipGlobalBtn"] = ("＋ 存入剪贴板到全局", "+ Save to Global"),
        ["Str_SaveClipTooltip"] = ("存入当前剪贴板", "Save Clipboard"),
        ["Str_ScreenshotTooltip"] = ("屏幕截图", "Screenshot"),
        ["Str_NewSnippetTooltip"] = ("新建片段", "New Snippet"),
        ["Str_TabCurrentApp"] = ("当前软件", "Current"),
        ["Str_TabGlobal"] = ("全局通用", "Global"),
        ["Str_TabAll"] = ("全部记录", "All"),
        ["Str_TabScreenshots"] = ("截图记录", "Captures"),
        ["Str_SearchPlaceholder"] = ("搜索", "Search"),
        ["Str_FilterAll"] = ("全部", "All"),
        ["Str_FilterText"] = ("文本", "Text"),
        ["Str_FilterImage"] = ("图片", "Image"),
        ["Str_FilterFiles"] = ("文件", "Files"),
        ["Str_FilterOther"] = ("其他", "Other"),
        ["Str_FilterFavorites"] = ("收藏", "Favorites"),
        ["Str_FilterFavoritesTooltip"] = ("仅显示已收藏条目", "Show favorites only"),
        ["Str_FavoriteAdd"] = ("收藏", "Favorite"),
        ["Str_FavoriteRemove"] = ("取消收藏", "Unfavorite"),
        ["Str_FavoritesScope"] = ("收藏内容", "Favorites"),
        ["Str_EmptyFavoritesTitle"] = ("暂无收藏内容", "No Favorites Yet"),
        ["Str_EmptyFavoritesHint"] = ("点击任意条目的 ★ 或右键即可加入收藏", "Click ★ on any clip or right-click to favorite"),
        ["Str_ToastFavorited"] = ("已加入收藏 ★", "Added to Favorites ★"),
        ["Str_ToastUnfavorited"] = ("已取消收藏", "Removed from Favorites"),
        ["Str_AutoPaste"] = ("点击直贴", "Auto-Paste"),
        ["Str_AutoPasteTooltip"] = ("单击条目后自动粘贴", "Paste immediately on click"),
        ["Str_EmptyTitle"] = ("暂无内容", "No Clips Yet"),
        ["Str_EmptyHint"] = ("点击「＋」存入剪贴板", "Click '+' to save clipboard"),
        ["Str_EmptyCompactH"] = ("点 ＋ 存入剪贴板", "Click + to save"),
        ["Str_EmptyCompactV"] = ("暂无条目", "Empty"),
        ["Str_DragMoveTooltip"] = ("按住拖动", "Drag to move"),
        ["Str_ResizeWindowTooltip"] = ("拖动调整大小", "Drag to resize"),
        ["Str_ResizeWidthTooltip"] = ("左右拖动调整宽度", "Drag to resize width"),
        ["Str_ResizeHeightTooltip"] = ("上下拖动调整高度", "Drag to resize height"),
        ["Str_EditItemTooltip"] = ("编辑", "Edit"),
        ["Str_DeleteItemTooltip"] = ("删除", "Delete"),
        ["Str_CopiedShort"] = ("已复制 ✓", "Copied ✓"),
        ["Str_CollapseHandleTooltip"] = ("滑入或点击展开 502Clip", "Hover or click to expand 502Clip"),

        // ViewModel dynamic labels
        ["Str_AutoFollowOn"] = ("自动跟随前台软件", "Auto-follow active app"),
        ["Str_AutoFollowOff"] = ("已锁定当前软件", "Locked to current app"),
        ["Str_LockExpandOn"] = ("常驻展开", "Keep expanded"),
        ["Str_LockExpandOff"] = ("贴边自动收缩", "Auto-hide on edge"),
        ["Str_PinGlobalUnpin"] = ("取消全局置顶", "Unpin from Global"),
        ["Str_PinAppUnpin"] = ("取消软件置顶", "Unpin from App"),
        ["Str_PinToApp"] = ("置顶到当前软件", "Pin to Current App"),
        ["Str_FooterCountFormat"] = ("{0} · {1} 条 · {2}", "{0} · {1} items · {2}"),
        ["Str_FooterAutoPaste"] = ("单击直贴", "Auto-Paste"),
        ["Str_FooterCopyOnly"] = ("单击复制", "Click to Copy"),
        ["Str_AllRecords"] = ("全部记录", "All Clips"),
        ["Str_TypeText"] = ("文本", "Text"),
        ["Str_TypeCode"] = ("代码", "Code"),
        ["Str_TypeImage"] = ("图片", "Image"),
        ["Str_TypeFiles"] = ("文件", "Files"),
        ["Str_TypeRichText"] = ("富文本", "Rich Text"),
        ["Str_TypeCustom"] = ("自定义", "Custom"),
        ["Str_TimeJustNow"] = ("刚刚", "Just now"),
        ["Str_TimeMinAgo"] = ("{0} 分钟前", "{0}m ago"),
        ["Str_TimeHourAgo"] = ("{0} 小时前", "{0}h ago"),
        ["Str_TimeYesterday"] = ("昨天 {0}", "Yesterday {0}"),

        // Toasts
        ["Str_ToastSavedGlobal"] = ("已存入全局通用 ✓", "Saved to Global ✓"),
        ["Str_ToastSavedApp"] = ("已存入「{0}」✓", "Saved to {0} ✓"),
        ["Str_ToastClipboardEmpty"] = ("剪贴板为空", "Clipboard is empty"),
        ["Str_ToastCopiedPlain"] = ("已复制纯文本 ✓", "Copied plain text ✓"),
        ["Str_ToastCopied"] = ("已写入剪贴板 ✓", "Copied ✓"),
        ["Str_ToastPastedPlain"] = ("已纯文本粘贴 ✓", "Pasted plain text ✓"),
        ["Str_ToastPasted"] = ("已直接粘贴 ✓", "Pasted ✓"),
        ["Str_ToastClipboardBusy"] = ("剪贴板正忙，请重试", "Clipboard busy, retry"),
        ["Str_ToastSnippetSaved"] = ("已保存片段 ✓", "Snippet saved ✓"),
        ["Str_ToastItemUpdated"] = ("已更新条目 ✓", "Updated ✓"),
        ["Str_ToastCopiedToApp"] = ("已复制到「{0}」", "Copied to {0}"),
        ["Str_ToastAutoFollowEnabled"] = ("已开启随软件切换", "Auto-follow enabled"),
        ["Str_ToastAutoFollowLocked"] = ("已锁定当前软件", "Locked to current app"),
        ["Str_ToastLockExpanded"] = ("已锁定常驻展开", "Locked expanded"),
        ["Str_ToastAutoCollapse"] = ("已开启贴边收缩", "Auto-hide enabled"),
        ["Str_ToastShotCopied"] = ("截图已复制 {0}×{1} ✓", "Screenshot copied {0}×{1} ✓"),
        ["Str_ToastShotCopyFailed"] = ("写入剪贴板失败", "Failed to copy screenshot"),
        ["Str_ToastShotSavedGlobal"] = ("截图已存入全局通用 ✓", "Screenshot saved to Global ✓"),
        ["Str_ToastShotSavedApp"] = ("截图已存入「{0}」✓", "Screenshot saved to {0} ✓"),
        ["Str_ToastShotSavedPng"] = ("已保存 PNG ✓", "Saved PNG ✓"),
        ["Str_ToastShotFailed"] = ("截图失败，请重试", "Screenshot failed"),
        ["Str_ToastPinnedWindow"] = ("已置顶「{0}」📌", "Pinned {0} 📌"),
        ["Str_ToastUnpinnedWindow"] = ("已取消置顶「{0}」", "Unpinned {0}"),
        ["Str_ToastUnpinnedAll"] = ("已取消全部 {0} 个置顶窗口", "Unpinned all {0} windows"),
        ["Str_ToastPinNeedTarget"] = ("请先切换到目标窗口", "Focus a target window first"),
        ["Str_ToastPinAdminRequired"] = ("管理员窗口需以管理员运行 502Clip", "Run 502Clip as Administrator for elevated windows"),
        ["Str_DropHintPin"] = ("松开即可置顶 · {0}", "Release to pin · {0}"),
        ["Str_DropHintUnpin"] = ("松开取消置顶 · {0}", "Release to unpin · {0}"),

        // Screenshot Overlay
        ["Str_ShotWindowTitle"] = ("502Clip 截图", "502Clip Capture"),
        ["Str_ShotHint"] = ("拖拽框选区域 · Esc 关闭", "Drag to select · Esc to close"),
        ["Str_ShotSaveToClip"] = ("存入 502Clip", "Save to 502Clip"),
        ["Str_ShotArchive"] = ("收录", "Archive"),
        ["Str_ShotArchiveTooltip"] = ("收录到截图记录", "Save to Captures"),
        ["Str_ShotSavePng"] = ("保存 PNG", "Save PNG"),
        ["Str_ShotSavePngTooltip"] = ("另存为 PNG", "Save as PNG"),
        ["Str_ShotCloseTooltip"] = ("关闭  Esc", "Close  Esc"),
        ["Str_ShotSaveDialogTitle"] = ("保存截图", "Save Screenshot"),
        ["Str_ShotCopiedBadge"] = ("{0} × {1} px · 已复制 ✓", "{0} × {1} px · Copied ✓"),
        ["Str_ShotToolRect"] = ("矩形", "Rectangle"),
        ["Str_ShotToolEllipse"] = ("椭圆", "Ellipse"),
        ["Str_ShotToolArrow"] = ("箭头", "Arrow"),
        ["Str_ShotToolPen"] = ("画笔", "Pen"),
        ["Str_ShotToolMosaic"] = ("马赛克", "Mosaic"),
        ["Str_ShotToolText"] = ("文字", "Text"),
        ["Str_ShotToolStepNumber"] = ("圆圈序号", "Step Number"),
        ["Str_ShotToolFrame"] = ("图片边框", "Image Frame"),
        ["Str_ShotToolOcr"] = ("文字识别", "OCR Text"),
        ["Str_ShotToolUndo"] = ("撤销  Ctrl+Z", "Undo  Ctrl+Z"),
        ["Str_ShotTextHint"] = ("输入文字，Enter 确认", "Type text, Enter to commit"),
        ["Str_ShotFrameNone"] = ("无边框", "None"),
        ["Str_ShotFrameMinimal"] = ("细边", "Border"),
        ["Str_ShotFrameCard"] = ("圆角卡片", "Card"),
        ["Str_ShotFrameElevated"] = ("阴影相框", "Frame"),
        ["Str_ShotOcrRecognizing"] = ("正在识别文字…", "Recognizing text…"),
        ["Str_ShotOcrEmpty"] = ("未识别到文字", "No text recognized"),
        ["Str_ShotOcrUnavailable"] = ("系统未安装 OCR 语言包", "Windows OCR language pack unavailable"),
        ["Str_ShotOcrCopySelected"] = ("复制选中", "Copy Selected"),
        ["Str_ShotOcrCopySelectedCount"] = ("复制选中 ({0})", "Copy ({0})"),
        ["Str_ShotOcrCopyAll"] = ("复制全部", "Copy All"),
        ["Str_ShotOcrSaveClip"] = ("存入 502Clip", "Save Text"),
        ["Str_ShotOcrSplitChars"] = ("拆字", "Chars"),
        ["Str_ShotOcrSmartPhrase"] = ("分词", "Words"),
        ["Str_ShotOcrSelectAll"] = ("全选", "All"),
        ["Str_ShotOcrClear"] = ("清空", "Clear"),
        ["Str_ShotOcrBack"] = ("返回", "Back"),
        ["Str_ShotOcrHint"] = ("单击或拖曳滑选词块 · Esc 返回", "Click or drag across chips · Esc to go back"),
        ["Str_ShotOcrPeekOriginal"] = ("按住看原图", "Hold to Peek"),
        ["Str_ShotOcrSelectedPreview"] = ("已选 {0} 项：{1}", "Selected ({0}): {1}"),
        ["Str_ShotCacheEmptyTitle"] = ("暂无截图记录", "No cached screenshots"),
        ["Str_ShotCacheEmptyHint"] = ("按 Alt+A 截图后点击「收录」即可保存在这里，点击可随时重新编辑", "Click Archive after Alt+A to save screenshots here for re-editing"),
        ["Str_ShotCacheDisabledHint"] = ("截图缓存已在偏好设置中关闭", "Screenshot cache is turned off in Settings"),
        ["Str_ShotCacheSummary"] = ("{0} / {1} MB · {2} 张", "{0} / {1} MB · {2}"),
        ["Str_ShotCacheClearBtn"] = ("清空", "Clear"),
        ["Str_ShotCacheClearConfirm"] = ("确认清空所有缓存截图记录吗？", "Clear all cached screenshots?"),
        ["Str_ShotCacheReEdit"] = ("重新编辑", "Re-edit"),
        ["Str_ShotCacheCopyImg"] = ("复制图片", "Copy Image"),
        ["Str_ShotCacheDelete"] = ("删除记录", "Delete"),
        ["Str_ShotCacheMetaAnnotations"] = ("{0} 处标注", "{0} edits"),
        ["Str_ShotCacheMetaFrame"] = ("边框", "Frame"),
        ["Str_ShotCacheDesktopTarget"] = ("桌面屏幕", "Desktop"),
        ["Str_ShotEditorTitle"] = ("重新编辑截图", "Edit Screenshot"),
        ["Str_ShotEditorSaveCache"] = ("保存更新", "Save Changes"),
        ["Str_ShotEditorCopy"] = ("复制图片", "Copy Image"),
        ["Str_SectionShotCache"] = ("截图缓存", "Screenshot Cache"),
        ["Str_OptEnableShotCache"] = ("启用截图缓存记录", "Enable screenshot cache history"),
        ["Str_LabelShotCacheMaxMb"] = ("最大缓存空间", "Max cache size"),
        ["Str_ShotCacheStatsFmt"] = ("当前占用：{0} · 共 {1} 张", "Used: {0} · {1} captures"),
        ["Str_BtnOpenCacheDir"] = ("打开缓存目录", "Open Cache Folder"),
        ["Str_BtnClearShotCache"] = ("清空截图缓存", "Clear Screenshot Cache"),
        ["Str_ToastOcrCopied"] = ("已复制识别文字", "Copied recognized text"),
        ["Str_ToastOcrSavedApp"] = ("识别文字已存入 {0}", "OCR text saved to {0}"),
        ["Str_ToastOcrSavedGlobal"] = ("识别文字已存入全局通用", "OCR text saved to Global"),
        ["Str_ToastShotCacheUpdated"] = ("已更新截图记录并复制", "Updated cached screenshot & copied"),
        ["Str_ToastShotArchived"] = ("已收录到截图记录", "Saved to Captures"),
        ["Str_ToastShotCacheDisabled"] = ("截图缓存已在设置中关闭", "Screenshot cache is disabled"),
        ["Str_ToastShotCacheCleared"] = ("已清空截图缓存", "Screenshot cache cleared"),

        // Context Menus & Tray
        ["Str_MenuAutoFollowChecked"] = ("✓ 自动跟随前台软件", "✓ Auto-follow active app"),
        ["Str_MenuAutoFollow"] = ("自动跟随前台软件", "Auto-follow active app"),
        ["Str_MenuGlobalChecked"] = ("✓ 全局通用", "✓ Global"),
        ["Str_MenuAllChecked"] = ("✓ 全部记录", "✓ All Clips"),
        ["Str_MenuScreenshotsChecked"] = ("✓ 截图记录", "✓ Captures"),
        ["Str_MenuCopyFull"] = ("复制原格式", "Copy Original"),
        ["Str_MenuCopyPlain"] = ("复制纯文本", "Copy Plain Text"),
        ["Str_MenuPinGlobal"] = ("存入全局通用", "Pin to Global"),
        ["Str_MenuCopyTo"] = ("复制到", "Copy To"),
        ["Str_TrayShowHide"] = ("显示 / 隐藏", "Show / Hide"),
        ["Str_TraySaveClip"] = ("存入剪贴板", "Save Clipboard"),
        ["Str_TrayScreenshot"] = ("屏幕截图", "Screenshot"),
        ["Str_TrayUnpinAll"] = ("取消窗口置顶", "Unpin All Windows"),
        ["Str_TrayDisplayMode"] = ("窗口形态", "Window Mode"),
        ["Str_TrayAutoCapture"] = ("自动监听剪贴板", "Auto-Monitor Clipboard"),
        ["Str_TraySettings"] = ("偏好设置...", "Preferences..."),
        ["Str_TrayOpenDataDir"] = ("打开数据目录", "Open Data Folder"),
        ["Str_TrayExit"] = ("退出", "Quit"),

        // Settings Window
        ["Str_SettingsTitle"] = ("偏好设置", "Preferences"),
        ["Str_SettingsTabGeneral"] = ("通用", "General"),
        ["Str_SettingsTabPrivacy"] = ("分组与隐私", "Groups & Privacy"),
        ["Str_SettingsTabData"] = ("数据与备份", "Data & Backup"),
        ["Str_SettingsTabAbout"] = ("关于", "About"),
        ["Str_SectionBehavior"] = ("行为", "Behavior"),
        ["Str_OptAutoPaste"] = ("单击条目直接粘贴", "Auto-paste on click"),
        ["Str_OptAutoCapture"] = ("自动监听系统剪贴板", "Automatically capture clipboard"),
        ["Str_OptAutoFollow"] = ("随前台软件切换列表", "Switch list with active app"),
        ["Str_OptTopmostBorder"] = ("置顶窗口显示边框", "Show border on pinned windows"),
        ["Str_OptUnpinOnExit"] = ("退出时取消窗口置顶", "Unpin windows on exit"),
        ["Str_SectionAppearance"] = ("外观", "Appearance"),
        ["Str_LabelLanguage"] = ("界面语言", "Language"),
        ["Str_LabelDisplayMode"] = ("窗口形态", "Window Mode"),
        ["Str_LabelDockEdge"] = ("贴边位置", "Dock Edge"),
        ["Str_DockRight"] = ("右侧贴边", "Right Edge"),
        ["Str_DockLeft"] = ("左侧贴边", "Left Edge"),
        ["Str_DockTop"] = ("顶部贴边", "Top Edge"),
        ["Str_DockNone"] = ("自由悬浮", "Floating"),
        ["Str_OptAutoHide"] = ("贴边自动收缩", "Auto-hide when docked"),
        ["Str_LabelCollapseDelay"] = ("收缩延迟", "Collapse Delay"),
        ["Str_LabelEdgeOpacity"] = ("贴边条不透明度", "Edge Strip Opacity"),
        ["Str_LabelGripPet"] = ("拖动桌宠", "Drag Grip Pet"),
        ["Str_GripPetTooltip"] = ("按住拖动 · 右键切换桌宠", "Drag to move · Right-click to switch pet"),
        ["Str_BtnManagePets"] = ("管理与导入桌宠...", "Manage & Import Pets..."),
        ["Str_BtnImportPet"] = ("导入 .502pet", "Import .502pet"),
        ["Str_BtnImportImagePet"] = ("选择图片 / GIF 动图", "Pick Image / GIF"),
        ["Str_BtnOpenPetsDir"] = ("打开桌宠目录", "Open Pets Folder"),
        ["Str_BtnDeletePet"] = ("删除", "Delete"),
        ["Str_BtnCopyPetSkill"] = ("复制 AI 创作提示词", "Copy AI Prompt"),
        ["Str_PetMenuSwitch"] = ("切换拖动桌宠", "Switch Drag Pet"),
        ["Str_PetMenuManage"] = ("管理桌宠...", "Manage Pets..."),
        ["Str_PetMgrTitle"] = ("桌宠管理", "Pet Manager"),
        ["Str_PetMgrSubtitle"] = ("点击卡片立即切换桌宠；使用软件时活泼动画，闲置 10 秒后自动静默。", "Click any card to activate. Animates while active and rests after 10s idle."),
        ["Str_PetMgrGalleryTitle"] = ("已安装桌宠", "Installed Pets"),
        ["Str_PetMgrDropHint"] = ("可将 GIF 动图、PNG/JPG 图片或 .502pet 桌宠文件直接拖曳至此导入", "Drag & drop any GIF, PNG/JPG image, or .502pet file here to import"),
        ["Str_PetMgrImportImgTitle"] = ("导入本地图片 / GIF 动图", "Import Local Image / GIF"),
        ["Str_PetMgrImportImgDesc"] = ("支持动态 GIF 与透明 PNG/JPG（推荐正方形透明底 ≤128px），导入后自动封装并启用。", "Supports animated GIF & transparent PNG/JPG (square ≤128px recommended)."),
        ["Str_PetMgrDiyTitle"] = ("参考素材与 AI 定制", "References & AI Creation"),
        ["Str_PetMgrDiyDesc"] = ("桌宠目录已内置 6 套 .502pet 参考文件，可复制修改或让 AI 生成同格式新动画。", "6 built-in .502pet reference files are in the pets folder for DIY or AI creation."),
        ["Str_PetMgrBadgeBuiltIn"] = ("内置", "Built-in"),
        ["Str_PetMgrBadgeCustom"] = ("自定义", "Custom"),
        ["Str_PetMgrBadgeActive"] = ("使用中", "Active"),
        ["Str_PetMgrAiPromptCopied"] = ("已复制 AI 桌宠创作提示词到剪贴板，可直接发给 AI 生成 .502pet！", "AI pet prompt copied! Paste it to any AI assistant to generate a .502pet."),
        ["Str_PetImageImportFilter"] = ("图片与动图 (*.gif;*.png;*.jpg;*.jpeg;*.bmp)|*.gif;*.png;*.jpg;*.jpeg;*.bmp", "Images & GIFs (*.gif;*.png;*.jpg;*.jpeg;*.bmp)|*.gif;*.png;*.jpg;*.jpeg;*.bmp"),
        ["Str_Pet502ImportFilter"] = ("502Clip 桌宠文件 (*.502pet)|*.502pet", "502Clip Pet File (*.502pet)|*.502pet"),
        ["Str_PetImportFilter"] = ("502Clip 桌宠与图片 (*.502pet;*.gif;*.png;*.jpg;*.bmp)|*.502pet;*.gif;*.png;*.jpg;*.bmp|502Clip 桌宠 (*.502pet)|*.502pet|动图/图片 (*.gif;*.png;*.jpg;*.bmp)|*.gif;*.png;*.jpg;*.bmp", "502Clip Pets & Images (*.502pet;*.gif;*.png;*.jpg;*.bmp)|*.502pet;*.gif;*.png;*.jpg;*.bmp|502Clip Pet (*.502pet)|*.502pet|GIF / Image (*.gif;*.png;*.jpg;*.bmp)|*.gif;*.png;*.jpg;*.bmp"),
        ["Str_MsgPetImportSuccess"] = ("已导入桌宠「{0}」并切换使用。", "Imported pet \"{0}\" and activated it."),
        ["Str_MsgPetImportFailed"] = ("导入桌宠失败：{0}", "Failed to import pet: {0}"),
        ["Str_MsgPetSkillHint"] = ("502Clip 独立桌宠格式为 .502pet（UTF-8 JSON），支持像素动画、矢量动画与 GIF/PNG。\n\nAI 创作 Skill 位于仓库：\nskills/502clip-pet-designer/SKILL.md\n\n将生成的 .502pet 文件放入以下目录后重启或重新打开设置即可使用：\n{0}", "502Clip uses the standalone .502pet UTF-8 JSON format supporting pixel animations, vector paths, and GIF/PNG.\n\nAI Designer Skill:\nskills/502clip-pet-designer/SKILL.md\n\nDrop generated .502pet files into:\n{0}"),
        ["Str_ToastPetSwitched"] = ("已切换桌宠：{0}", "Switched pet: {0}"),
        ["Str_SectionSystem"] = ("系统", "System"),
        ["Str_OptStartup"] = ("开机自动启动", "Launch at startup"),
        ["Str_LabelHotkey"] = ("截图快捷键", "Screenshot Hotkey"),
        ["Str_HotkeySummary"] = ("仅注册全局截图快捷键，不占用其他系统组合键", "Only registers the global screenshot shortcut"),
        ["Str_SectionSharedGroups"] = ("共享分组", "Shared Groups"),
        ["Str_SharedGroupsDesc"] = ("相同分组名称的软件共享同一份剪贴板列表，双击分组列即可修改。", "Apps with the same group name share one clipboard list. Double-click Group to edit."),
        ["Str_ColApp"] = ("软件", "App"),
        ["Str_ColProcess"] = ("进程", "Process"),
        ["Str_ColGroup"] = ("分组", "Group"),
        ["Str_SectionIgnored"] = ("忽略进程", "Ignored Processes"),
        ["Str_SectionDataFile"] = ("数据文件", "Database"),
        ["Str_BtnOpenDir"] = ("打开所在目录", "Show in Explorer"),
        ["Str_DbStatsFormat"] = ("{0} 条记录 · 置顶 {1} 条 · {2}", "{0} clips · {1} pinned · {2}"),
        ["Str_SectionLimits"] = ("容量限制", "Storage Limits"),
        ["Str_LabelMaxPerApp"] = ("单软件上限", "Per-App Limit"),
        ["Str_LabelMaxGlobal"] = ("全局总上限", "Global Limit"),
        ["Str_LabelMaxItemMb"] = ("单条体积上限", "Max Item Size"),
        ["Str_UnitItems"] = ("条", "items"),
        ["Str_SectionBackup"] = ("备份与恢复", "Backup & Restore"),
        ["Str_BtnExport"] = ("导出备份...", "Export..."),
        ["Str_BtnMergeImport"] = ("合并导入...", "Merge Import..."),
        ["Str_BtnReplaceImport"] = ("覆盖恢复...", "Restore..."),
        ["Str_BtnClearHistory"] = ("清空历史", "Clear History"),
        ["Str_MsgExportSuccess"] = ("已导出备份：\n{0}", "Backup exported:\n{0}"),
        ["Str_MsgExportFailed"] = ("导出失败：{0}", "Export failed: {0}"),
        ["Str_MsgMergeSuccess"] = ("合并导入完成，新增 {0} 条记录。", "Merged {0} new clips."),
        ["Str_MsgImportFailed"] = ("导入失败：{0}", "Import failed: {0}"),
        ["Str_MsgReplaceConfirm"] = ("覆盖恢复将替换当前所有记录，确定继续吗？", "Restore will replace all existing clips. Continue?"),
        ["Str_MsgReplaceSuccess"] = ("已恢复备份，当前共 {0} 条记录。", "Restored {0} clips."),
        ["Str_MsgClearConfirm"] = ("确定清空所有未置顶的历史记录吗？已置顶片段将保留。", "Clear all unpinned history? Pinned clips will be kept."),
        ["Str_MsgClearSuccess"] = ("已清理 {0} 条历史记录。", "Cleared {0} clips."),

        // About Tab
        ["Str_AboutTagline"] = ("按软件自动切换的轻量化桌面剪贴板", "App-aware floating clipboard manager for Windows"),
        ["Str_AboutAuthorLabel"] = ("作者", "Author"),
        ["Str_AboutVersionLabel"] = ("版本", "Version"),
        ["Str_AboutRuntimeLabel"] = ("运行环境", "Runtime"),
        ["Str_AboutRepoLabel"] = ("开源仓库", "GitHub"),
        ["Str_AboutCopyRepo"] = ("访问仓库", "Open Repository"),

        // Snippet Editor
        ["Str_EditorTitleNew"] = ("新建片段", "New Snippet"),
        ["Str_EditorTitleEdit"] = ("编辑条目", "Edit Clip"),
        ["Str_EditorTitle"] = ("标题", "Title"),
        ["Str_EditorScope"] = ("归属范围", "Scope"),
        ["Str_EditorNote"] = ("备注", "Note"),
        ["Str_EditorContent"] = ("内容", "Content"),
        ["Str_EditorBinaryHint"] = ("非纯文本条目仅支持修改元信息", "Metadata only for non-text items"),
        ["Str_EditorScopeAppPinned"] = ("置顶到「{0}」", "Pin to {0}"),
        ["Str_EditorScopeGlobal"] = ("全局通用", "Global"),
        ["Str_EditorScopeApp"] = ("当前软件", "Current App"),
        ["Str_EditorEmptyContent"] = ("内容不能为空。", "Content cannot be empty.")
    };

    public static IReadOnlyCollection<string> AllKeys => Entries.Keys;

    public static string NormalizeLanguage(string? language) =>
        string.Equals(language?.Trim(), EnUs, StringComparison.OrdinalIgnoreCase) ? EnUs : ZhCn;

    public static void SetLanguage(string? language)
    {
        var normalized = NormalizeLanguage(language);
        if (string.Equals(_currentLanguage, normalized, StringComparison.Ordinal))
            return;

        _currentLanguage = normalized;
        LanguageChanged?.Invoke(null, normalized);
    }

    public static string T(string key)
    {
        if (!Entries.TryGetValue(key, out var pair))
            return key;
        return IsEnglish ? pair.En : pair.Zh;
    }

    public static string F(string key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, T(key), args);

    public static IEnumerable<KeyValuePair<string, string>> GetStringsFor(string? language)
    {
        bool en = string.Equals(NormalizeLanguage(language), EnUs, StringComparison.Ordinal);
        foreach (var (key, pair) in Entries)
            yield return new KeyValuePair<string, string>(key, en ? pair.En : pair.Zh);
    }
}
