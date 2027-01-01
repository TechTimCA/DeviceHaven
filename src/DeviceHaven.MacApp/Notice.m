#import "App.h"

@interface DHNoticeView : NSVisualEffectView
@property (copy) void (^click)(void);
@end

static NSMutableArray<void (^)(void)> *s_waiting;
static NSPanel *s_panel;

static void Close(void) {
    [s_panel orderOut:nil];
    s_panel = nil;
    if (!s_waiting.count) return;
    void (^next)(void) = s_waiting.firstObject;
    [s_waiting removeObjectAtIndex:0];
    next();
}

@implementation DHNoticeView
- (void)mouseUp:(NSEvent *)event {
    void (^click)(void) = self.click;
    Close();
    if (click) click();
}
- (BOOL)acceptsFirstMouse:(NSEvent *)event { return YES; }
- (void)close:(id)sender { Close(); }
@end

static NSTextField *Words(NSString *text, CGFloat size, NSFontWeight weight, NSColor *color) {
    NSTextField *label = [NSTextField wrappingLabelWithString:text];
    label.font = [NSFont systemFontOfSize:size weight:weight];
    label.textColor = color;
    label.selectable = NO;
    label.maximumNumberOfLines = 6;
    label.preferredMaxLayoutWidth = 250;
    return label;
}

static void Show(NSString *title, NSString *text, BOOL stays, void (^click)(void)) {
    DHNoticeView *view = [DHNoticeView new];
    view.click = click;
    view.material = NSVisualEffectMaterialPopover;
    view.state = NSVisualEffectStateActive;
    view.wantsLayer = YES;
    view.layer.cornerRadius = 14;
    view.layer.masksToBounds = YES;
    NSImageView *icon = [NSImageView imageViewWithImage:[NSWorkspace.sharedWorkspace iconForFile:NSBundle.mainBundle.bundlePath]];
    NSStackView *words = [NSStackView stackViewWithViews:@[Words(title, 13, NSFontWeightSemibold, NSColor.labelColor), Words(text, 12, NSFontWeightRegular, NSColor.secondaryLabelColor)]];
    words.orientation = NSUserInterfaceLayoutOrientationVertical;
    words.alignment = NSLayoutAttributeLeading;
    words.spacing = 3;
    NSButton *close = [NSButton buttonWithImage:[NSImage imageWithSystemSymbolName:@"xmark" accessibilityDescription:@"Close"] target:view action:@selector(close:)];
    close.bordered = NO;
    for (NSView *v in @[icon, words, close]) {
        v.translatesAutoresizingMaskIntoConstraints = NO;
        [view addSubview:v];
    }
    [NSLayoutConstraint activateConstraints:@[
        [icon.leadingAnchor constraintEqualToAnchor:view.leadingAnchor constant:12], [icon.topAnchor constraintEqualToAnchor:view.topAnchor constant:14],
        [icon.widthAnchor constraintEqualToConstant:36], [icon.heightAnchor constraintEqualToConstant:36],
        [words.leadingAnchor constraintEqualToAnchor:icon.trailingAnchor constant:10], [words.topAnchor constraintEqualToAnchor:view.topAnchor constant:14],
        [words.widthAnchor constraintEqualToConstant:250], [words.bottomAnchor constraintLessThanOrEqualToAnchor:view.bottomAnchor constant:-14],
        [view.bottomAnchor constraintGreaterThanOrEqualToAnchor:icon.bottomAnchor constant:14],
        [close.leadingAnchor constraintEqualToAnchor:words.trailingAnchor constant:6], [close.topAnchor constraintEqualToAnchor:view.topAnchor constant:12],
        [close.trailingAnchor constraintEqualToAnchor:view.trailingAnchor constant:-10], [close.widthAnchor constraintEqualToConstant:16]]];

    NSPanel *panel = [[NSPanel alloc] initWithContentRect:NSMakeRect(0, 0, 340, 64) styleMask:NSWindowStyleMaskBorderless | NSWindowStyleMaskNonactivatingPanel backing:NSBackingStoreBuffered defer:NO];
    panel.releasedWhenClosed = NO;
    panel.opaque = NO;
    panel.backgroundColor = NSColor.clearColor;
    panel.hasShadow = YES;
    panel.level = NSStatusWindowLevel;
    panel.hidesOnDeactivate = NO;
    panel.collectionBehavior = NSWindowCollectionBehaviorCanJoinAllSpaces | NSWindowCollectionBehaviorFullScreenAuxiliary;
    panel.contentView = view;
    [view layoutSubtreeIfNeeded];
    NSSize size = view.fittingSize;
    NSRect screen = (NSScreen.mainScreen ?: NSScreen.screens.firstObject).visibleFrame;
    [panel setFrame:NSMakeRect(NSMaxX(screen) - size.width - 14, NSMaxY(screen) - size.height - 14, size.width, size.height) display:YES];
    [panel orderFrontRegardless];
    s_panel = panel;
    NSAccessibilityPostNotificationWithUserInfo(NSApp, NSAccessibilityAnnouncementRequestedNotification,
        @{ NSAccessibilityAnnouncementKey: [NSString stringWithFormat:@"%@. %@", title, text], NSAccessibilityPriorityKey: @(NSAccessibilityPriorityHigh) });
    if (!stays) dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 12 * NSEC_PER_SEC), dispatch_get_main_queue(), ^{ if (s_panel == panel) Close(); });
}

void DHNotice(NSString *title, NSString *text, BOOL stays, void (^click)(void)) {
    if (!s_waiting) s_waiting = [NSMutableArray array];
    if (!s_panel) Show(title, text, stays, click);
    else if (s_waiting.count < 5) [s_waiting addObject:^{ Show(title, text, stays, click); }];
}
