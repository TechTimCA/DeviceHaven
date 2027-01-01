#import "Screen.h"

// ---------- "May they connect?" ----------

void DHAskPerson(NSString *admin, BOOL viewOnly, void (^answered)(BOOL)) {
    NSAlert *alert = [NSAlert new];
    alert.messageText = [NSString stringWithFormat:viewOnly ? @"%@ wants to see this Mac's screen" : @"%@ wants to connect to this Mac", admin];
    alert.informativeText = viewOnly
        ? @"They'll see this screen, but can't use the mouse or keyboard. You can stop it at any time from the bar at the top of the screen."
        : @"They'll see this screen and can use the mouse and keyboard. You can stop it at any time from the bar at the top of the screen.";
    NSButton *allow = [alert addButtonWithTitle:@"Allow"];
    allow.keyEquivalent = @"";   // never by pressing Return while typing something else
    NSButton *refuse = [alert addButtonWithTitle:@"Don't Allow"];
    refuse.keyEquivalent = @"\033";
    alert.window.level = NSStatusWindowLevel;
    alert.window.collectionBehavior = NSWindowCollectionBehaviorCanJoinAllSpaces | NSWindowCollectionBehaviorFullScreenAuxiliary;
    [NSApp activateIgnoringOtherApps:YES];
    [[NSSound soundNamed:@"Glass"] play];
    answered([alert runModal] == NSAlertFirstButtonReturn);
}

// ---------- The bar at the top while someone is connected ----------

@interface DHActions : NSObject <NSWindowDelegate, NSTextFieldDelegate>
@end

static DHActions *s_actions;
static NSPanel *s_banner;
static NSWindow *s_chat, *s_guide;
static NSTextView *s_chatText;
static NSString *s_admin;
static NSTextField *s_screenState, *s_controlState, *s_guideText;
static NSString *const s_guideSteps = @"macOS wants you to allow that first, once. Click each button, then switch on \"DeviceHaven Remote Screen\" in the list that opens. macOS asks for your password. If it offers to quit and reopen the app, choose Later.";
static NSButton *s_screenButton, *s_controlButton;

static NSTextField *Label(NSString *text, CGFloat size, NSFontWeight weight) {
    NSTextField *label = [NSTextField wrappingLabelWithString:text];
    label.font = [NSFont systemFontOfSize:size weight:weight];
    label.selectable = NO;
    label.preferredMaxLayoutWidth = 420;
    return label;
}

static DHActions *Actions(void) { return s_actions ?: (s_actions = [DHActions new]); }

static void PlaceBanner(void) {
    NSRect screen = NSScreen.mainScreen.visibleFrame, bar = s_banner.frame;
    [s_banner setFrameOrigin:NSMakePoint(NSMidX(screen) - bar.size.width / 2, NSMaxY(screen) - bar.size.height - 6)];
}

void DHShowBanner(NSString *admin, BOOL viewOnly) {
    s_admin = admin;
    NSTextField *text = [NSTextField labelWithString:[NSString stringWithFormat:viewOnly ? @"%@ can see this screen" : @"%@ is connected to this Mac", admin]];
    text.font = [NSFont systemFontOfSize:13 weight:NSFontWeightMedium];
    text.lineBreakMode = NSLineBreakByTruncatingTail;
    [text.widthAnchor constraintLessThanOrEqualToConstant:360].active = YES;
    NSButton *chat = [NSButton buttonWithTitle:@"Chat" target:Actions() action:@selector(openChat:)];
    NSButton *stop = [NSButton buttonWithTitle:@"Stop" target:Actions() action:@selector(stop:)];
    stop.bezelColor = NSColor.systemRedColor;
    NSImageView *dot = [NSImageView imageViewWithImage:[NSImage imageWithSystemSymbolName:@"rectangle.inset.filled.and.person.filled" accessibilityDescription:nil]
                            ?: [NSImage imageWithSystemSymbolName:@"display" accessibilityDescription:nil]];
    dot.contentTintColor = NSColor.systemRedColor;
    NSStackView *row = [NSStackView stackViewWithViews:@[dot, text, chat, stop]];
    row.spacing = 10;
    row.edgeInsets = NSEdgeInsetsMake(8, 14, 8, 10);
    NSVisualEffectView *back = [NSVisualEffectView new];
    back.material = NSVisualEffectMaterialHUDWindow;
    back.state = NSVisualEffectStateActive;
    back.wantsLayer = YES;
    back.layer.cornerRadius = 12;
    back.layer.masksToBounds = YES;
    row.translatesAutoresizingMaskIntoConstraints = NO;
    [back addSubview:row];
    [NSLayoutConstraint activateConstraints:@[
        [row.leadingAnchor constraintEqualToAnchor:back.leadingAnchor], [row.trailingAnchor constraintEqualToAnchor:back.trailingAnchor],
        [row.topAnchor constraintEqualToAnchor:back.topAnchor], [row.bottomAnchor constraintEqualToAnchor:back.bottomAnchor]]];
    s_banner = [[NSPanel alloc] initWithContentRect:NSMakeRect(0, 0, 10, 10) styleMask:NSWindowStyleMaskBorderless | NSWindowStyleMaskNonactivatingPanel
                                            backing:NSBackingStoreBuffered defer:NO];
    s_banner.releasedWhenClosed = NO;
    s_banner.contentView = back;
    s_banner.opaque = NO;
    s_banner.backgroundColor = NSColor.clearColor;
    s_banner.level = NSStatusWindowLevel;
    s_banner.hidesOnDeactivate = NO;
    s_banner.movableByWindowBackground = YES;
    s_banner.collectionBehavior = NSWindowCollectionBehaviorCanJoinAllSpaces | NSWindowCollectionBehaviorFullScreenAuxiliary | NSWindowCollectionBehaviorStationary;
    NSSize size = row.fittingSize;
    [s_banner setContentSize:size];
    s_banner.contentMinSize = s_banner.contentMaxSize = size;   // or dragging its edge stretches it
    PlaceBanner();
    [s_banner orderFrontRegardless];
    [NSNotificationCenter.defaultCenter addObserverForName:NSApplicationDidChangeScreenParametersNotification object:nil queue:NSOperationQueue.mainQueue
                                                usingBlock:^(NSNotification *n) { PlaceBanner(); }];
}

// ---------- Chat ----------

static void MakeChat(void) {
    if (s_chat) return;
    s_chat = [[NSWindow alloc] initWithContentRect:NSMakeRect(0, 0, 360, 320) styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskClosable | NSWindowStyleMaskResizable
                                           backing:NSBackingStoreBuffered defer:NO];
    s_chat.releasedWhenClosed = NO;
    s_chat.title = [NSString stringWithFormat:@"Chat with %@", s_admin ?: @"your IT person"];
    s_chat.level = NSFloatingWindowLevel;
    s_chat.contentMinSize = NSMakeSize(260, 200);
    NSScrollView *scroll = [NSTextView scrollableTextView];
    s_chatText = scroll.documentView;
    s_chatText.editable = NO;
    s_chatText.textContainerInset = NSMakeSize(8, 8);
    scroll.frame = NSMakeRect(0, 44, 360, 276);
    scroll.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
    NSTextField *reply = [[NSTextField alloc] initWithFrame:NSMakeRect(10, 10, 340, 24)];
    reply.placeholderString = @"Write a reply and press Return";
    reply.autoresizingMask = NSViewWidthSizable;
    reply.target = Actions();
    reply.action = @selector(reply:);
    [s_chat.contentView addSubview:scroll];
    [s_chat.contentView addSubview:reply];
    s_chat.initialFirstResponder = reply;
    // Bottom right, clear of the bar at the top and the middle of the screen.
    NSRect screen = NSScreen.mainScreen.visibleFrame;
    [s_chat setFrameOrigin:NSMakePoint(NSMaxX(screen) - s_chat.frame.size.width - 20, NSMinY(screen) + 20)];
}

static void ChatLine(NSString *who, NSString *text) {
    NSMutableAttributedString *line = [[NSMutableAttributedString alloc] initWithString:[who stringByAppendingString:@"\n"]
        attributes:@{ NSFontAttributeName: [NSFont systemFontOfSize:11 weight:NSFontWeightSemibold], NSForegroundColorAttributeName: NSColor.secondaryLabelColor }];
    [line appendAttributedString:[[NSAttributedString alloc] initWithString:[text stringByAppendingString:@"\n\n"]
        attributes:@{ NSFontAttributeName: [NSFont systemFontOfSize:13], NSForegroundColorAttributeName: NSColor.labelColor }]];
    [s_chatText.textStorage appendAttributedString:line];
    [s_chatText scrollToEndOfDocument:nil];
}

void DHShowChat(NSString *admin, NSString *text) {
    s_admin = admin;
    MakeChat();
    ChatLine(admin, text);
    if (!s_chat.visible) [[NSSound soundNamed:@"Glass"] play];
    [s_chat orderFrontRegardless];
}

// ---------- What to switch on, when macOS doesn't allow it yet ----------

BOOL DHGuideShowing(void) { return s_guide != nil; }

/// The app itself as a picture that can be dragged into the list in System Settings, for when it isn't there by itself.
@interface DHDragIcon : NSImageView <NSDraggingSource>
@end

@implementation DHDragIcon
- (NSDragOperation)draggingSession:(NSDraggingSession *)session sourceOperationMaskForDraggingContext:(NSDraggingContext)context { return NSDragOperationCopy | NSDragOperationLink | NSDragOperationGeneric; }
- (BOOL)acceptsFirstMouse:(NSEvent *)event { return YES; }
- (BOOL)mouseDownCanMoveWindow { return NO; }
- (void)mouseDown:(NSEvent *)event {
    NSDraggingItem *item = [[NSDraggingItem alloc] initWithPasteboardWriter:NSBundle.mainBundle.bundleURL];
    [item setDraggingFrame:self.bounds contents:self.image];
    [self beginDraggingSessionWithItems:@[item] event:event source:self];
}
@end

static void AskForScreen(void) { CGRequestScreenCaptureAccess(); }
static void AskForControl(void) { AXIsProcessTrustedWithOptions((__bridge CFDictionaryRef)@{ (__bridge NSString *)kAXTrustedCheckOptionPrompt: @YES }); }

static void CheckAgain(void) {
    // This app may not notice until it starts again, so a fresh copy of it looks.
    NSTask *check = [NSTask new];
    check.executableURL = NSBundle.mainBundle.executableURL;
    check.arguments = @[@"--check"];
    check.terminationHandler = ^(NSTask *task) {
        int allowed = task.terminationStatus;
        dispatch_async(dispatch_get_main_queue(), ^{
            BOOL screen = allowed & 1, control = allowed & 2;
            s_screenState.stringValue = screen ? @"✓ Allowed" : @"Not allowed yet";
            s_controlState.stringValue = control ? @"✓ Allowed" : @"Not allowed yet";
            s_screenState.textColor = screen ? NSColor.systemGreenColor : NSColor.secondaryLabelColor;
            s_controlState.textColor = control ? NSColor.systemGreenColor : NSColor.secondaryLabelColor;
            s_screenButton.enabled = !screen;
            s_controlButton.enabled = !control;
            // One question from macOS at a time: the second once the first is done.
            static BOOL askedControl;
            if (screen && !control && !askedControl) { askedControl = YES; AskForControl(); }
            s_guideText.stringValue = screen && control ? @"All set. Your IT team can now help you on this Mac. You can close this window." : s_guideSteps;
            static int told = -1;
            if (told == allowed) return;
            told = allowed;
            dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{ DHSendState(screen, control); });
        });
    };
    [check launchAndReturnError:nil];
}

void DHShowGuide(NSString *admin) {
    if (s_guide) return;
    s_guide = [[NSWindow alloc] initWithContentRect:NSMakeRect(0, 0, 460, 100) styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskClosable backing:NSBackingStoreBuffered defer:NO];
    s_guide.releasedWhenClosed = NO;
    s_guide.title = DH_NAME;
    s_guide.delegate = Actions();
    s_screenState = Label(@"", 12, NSFontWeightRegular);
    s_controlState = Label(@"", 12, NSFontWeightRegular);
    s_screenButton = [NSButton buttonWithTitle:@"Open Settings" target:Actions() action:@selector(openScreenSettings:)];
    s_controlButton = [NSButton buttonWithTitle:@"Open Settings" target:Actions() action:@selector(openControlSettings:)];
    NSGridView *grid = [NSGridView gridViewWithViews:@[
        @[Label(@"1. See the screen", 13, NSFontWeightMedium), s_screenState, s_screenButton],
        @[Label(@"2. Use the mouse and keyboard", 13, NSFontWeightMedium), s_controlState, s_controlButton]]];
    grid.rowSpacing = 10;
    grid.columnSpacing = 14;
    grid.rowAlignment = NSGridRowAlignmentFirstBaseline;
    DHDragIcon *icon = [DHDragIcon new];
    icon.image = [NSWorkspace.sharedWorkspace iconForFile:NSBundle.mainBundle.bundlePath];
    [icon.widthAnchor constraintEqualToConstant:44].active = YES;
    [icon.heightAnchor constraintEqualToConstant:44].active = YES;
    NSTextField *dragText = Label(@"Not in the list? Drag this icon into it.", 12, NSFontWeightRegular);
    NSStackView *missing = [NSStackView stackViewWithViews:@[icon, dragText]];
    missing.spacing = 10;
    s_guideText = Label(s_guideSteps, 13, NSFontWeightRegular);
    NSButton *close = [NSButton buttonWithTitle:@"Close" target:s_guide action:@selector(performClose:)];
    NSStackView *all = [NSStackView stackViewWithViews:@[
        Label(@"Let your IT team help you on this Mac", 15, NSFontWeightSemibold),
        s_guideText,
        grid,
        missing,
        Label(@"DeviceHaven only looks at the screen while someone is connected, and a bar at the top shows when that is.", 12, NSFontWeightRegular),
        close]];
    all.orientation = NSUserInterfaceLayoutOrientationVertical;
    all.alignment = NSLayoutAttributeLeading;
    all.spacing = 14;
    all.edgeInsets = NSEdgeInsetsMake(20, 20, 20, 20);
    for (NSView *view in all.views) if ([view isKindOfClass:NSTextField.class]) [view.widthAnchor constraintLessThanOrEqualToConstant:420].active = YES;
    all.translatesAutoresizingMaskIntoConstraints = NO;
    [s_guide.contentView addSubview:all];
    NSView *content = s_guide.contentView;
    [NSLayoutConstraint activateConstraints:@[
        [all.leadingAnchor constraintEqualToAnchor:content.leadingAnchor], [all.trailingAnchor constraintEqualToAnchor:content.trailingAnchor],
        [all.topAnchor constraintEqualToAnchor:content.topAnchor], [all.bottomAnchor constraintEqualToAnchor:content.bottomAnchor],
        [all.widthAnchor constraintEqualToConstant:460]]];
    // To the left: macOS puts its own question in the middle, and this window would cover it.
    [s_guide layoutIfNeeded];
    NSRect screen = (NSScreen.mainScreen ?: NSScreen.screens.firstObject).visibleFrame;
    [s_guide setFrameTopLeftPoint:NSMakePoint(NSMinX(screen) + 24, NSMaxY(screen) - 60)];
    [NSApp activateIgnoringOtherApps:YES];
    [s_guide makeKeyAndOrderFront:nil];
    // Asking is what puts the app in macOS's list. Without it, somebody who opens System Settings by hand finds nothing there.
    if (!CGPreflightScreenCaptureAccess()) AskForScreen();
    CheckAgain();
    [NSTimer scheduledTimerWithTimeInterval:3 repeats:YES block:^(NSTimer *timer) { CheckAgain(); }];
    [NSTimer scheduledTimerWithTimeInterval:30 * 60 repeats:NO block:^(NSTimer *timer) { exit(0); }];
}

@implementation DHActions

- (void)stop:(id)sender {
    dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
        DHSendJson(@{ @"t": @"failed", @"s": @"The person at the Mac stopped it." });
        DHFinish();
    });
}

- (void)openChat:(id)sender {
    MakeChat();
    [NSApp activateIgnoringOtherApps:YES];
    [s_chat makeKeyAndOrderFront:nil];
}

- (void)reply:(NSTextField *)sender {
    NSString *text = DHString([sender.stringValue stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet], 1000);
    if (!text.length) return;
    sender.stringValue = @"";
    ChatLine(@"You", text);
    dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{ DHSendJson(@{ @"t": @"chat", @"s": text }); });
}

// Asking macOS first is what puts the app in the list, switched off.
- (void)openScreenSettings:(id)sender {
    AskForScreen();
    [NSWorkspace.sharedWorkspace openURL:[NSURL URLWithString:@"x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture"]];
}

- (void)openControlSettings:(id)sender {
    AskForControl();
    [NSWorkspace.sharedWorkspace openURL:[NSURL URLWithString:@"x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility"]];
}

- (void)windowWillClose:(NSNotification *)notification { exit(0); }
@end
