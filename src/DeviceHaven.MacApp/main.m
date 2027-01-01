#import "App.h"
#import <WebKit/WebKit.h>

static NSString *const SoftwareUpdate = @"x-apple.systempreferences:com.apple.Software-Update-Settings.extension";

@interface DHApp : NSObject <NSApplicationDelegate, NSWindowDelegate, NSMenuDelegate, WKScriptMessageHandler, WKNavigationDelegate, WKUIDelegate>
@end

@implementation DHApp {
    NSStatusItem *_icon;
    NSWindow *_window;
    WKWebView *_web;
    BOOL _ready, _asking, _heard;
    NSString *_page, *_name, *_logoPath, *_logo, *_snapshots;
    NSDate *_logoTime, *_lastReminder, *_plannedWarning;
    NSDictionary *_status;
    NSMutableSet<NSString *> *_seen;
    id<NSObject> _awake;
}

- (void)applicationDidFinishLaunching:(NSNotification *)notification {
    NSArray<NSString *> *args = NSProcessInfo.processInfo.arguments;
    NSUInteger snapshot = [args indexOfObject:@"--snapshot"];   // pictures of its own pages, for the build's check
    if (snapshot != NSNotFound && snapshot + 1 < args.count) _snapshots = args[snapshot + 1];
    if (!_snapshots)
        for (NSRunningApplication *other in [NSRunningApplication runningApplicationsWithBundleIdentifier:NSBundle.mainBundle.bundleIdentifier])
            if (other.processIdentifier != getpid() && !other.terminated) {
                [other activateWithOptions:0];
                exit(0);
            }
    _name = @"DeviceHaven";
    _page = @"home";
    _seen = [NSMutableSet setWithArray:[NSUserDefaults.standardUserDefaults stringArrayForKey:@"seen"] ?: @[]];
    // Without this, macOS lets an app that has no window sleep for minutes, and notices would come late.
    _awake = [NSProcessInfo.processInfo beginActivityWithOptions:NSActivityUserInitiatedAllowingIdleSystemSleep reason:@"Showing notices from IT"];
    [self makeMainMenu];
    NSTimer *timer = [NSTimer scheduledTimerWithTimeInterval:10 repeats:YES block:^(NSTimer *t) { [self refresh]; }];
    timer.tolerance = 2;
    [NSTimer scheduledTimerWithTimeInterval:5 repeats:YES block:^(NSTimer *t) { if (self->_window.visible) [self refresh]; }];
    [NSWorkspace.sharedWorkspace.notificationCenter addObserverForName:NSWorkspaceDidWakeNotification object:nil queue:NSOperationQueue.mainQueue usingBlock:^(NSNotification *n) {
        // The network needs a moment. Then the console sees at once that this Mac is back.
        dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 6 * NSEC_PER_SEC), dispatch_get_main_queue(), ^{ DHAsk(@{ @"action": @"syncNow" }, ^(NSDictionary *reply) { [self refresh]; }); });
    }];
    [self refresh];
    if (_snapshots) { [self show:@"home"]; [self takeSnapshots]; }
    else if (![args containsObject:@"--background"]) [self show:@"home"];
}

/// Opened again from the Applications folder, the Dock or Spotlight.
- (BOOL)applicationShouldHandleReopen:(NSApplication *)app hasVisibleWindows:(BOOL)visible {
    [self show:nil];
    return NO;
}

- (BOOL)applicationShouldTerminateAfterLastWindowClosed:(NSApplication *)app { return NO; }
- (BOOL)applicationSupportsSecureRestorableState:(NSApplication *)app { return YES; }

// ---------- What the agent says ----------

- (void)refresh {
    if (_asking) return;
    _asking = YES;
    BOOL full = _window != nil;
    DHAsk(@{ @"action": full ? @"portal" : @"status" }, ^(NSDictionary *reply) {
        self->_asking = NO;
        [self took:DHIs(NSDictionary, reply[@"status"])];
        if (full) [self sendState];
    });
}

- (void)took:(NSDictionary *)status {
    _status = status;
    NSString *name = DHIs(NSString, status[@"appName"]);
    if (name.length) _name = name;
    _window.title = _name;
    BOOL show = status ? [DHIs(NSNumber, status[@"showTrayIcon"]) boolValue] : _icon != nil || !_heard;
    if (show && !_icon) {
        _icon = [NSStatusBar.systemStatusBar statusItemWithLength:NSSquareStatusItemLength];
        _icon.menu = [NSMenu new];
        _icon.menu.delegate = self;
    } else if (!show && _icon) {
        [NSStatusBar.systemStatusBar removeStatusItem:_icon];
        _icon = nil;
    }
    BOOL fine = [DHIs(NSNumber, status[@"connected"]) boolValue] && ![self restart];
    NSImage *image = [NSImage imageWithSystemSymbolName:fine ? @"checkmark.shield" : @"exclamationmark.shield" accessibilityDescription:_name];
    image.template = YES;
    _icon.button.image = image;
    _icon.button.toolTip = [NSString stringWithFormat:@"%@: %@", _name, [self statusLine]];
    if (!status || _snapshots) return;
    [self showNotices];
    [self remindAboutRestart];
}

- (NSDictionary *)restart {
    NSDictionary *r = DHIs(NSDictionary, _status[@"restart"]);
    return [DHIs(NSNumber, r[@"initiated"]) boolValue] ? nil : r;
}

- (NSString *)statusLine {
    if (!_status) return @"the agent isn't running";
    if (![DHIs(NSNumber, _status[@"connected"]) boolValue]) return @"can't reach your IT team's server";
    if ([self restart]) return @"restart needed";
    NSInteger updates = [DHIs(NSNumber, _status[@"updatesWaiting"]) integerValue];
    return updates == 1 ? @"1 update waiting" : updates > 1 ? [NSString stringWithFormat:@"%ld updates waiting", (long)updates] : @"this Mac is up to date";
}

static NSString *When(NSDate *date) {
    NSDateFormatter *f = [NSDateFormatter new];
    f.doesRelativeDateFormatting = YES;
    f.dateStyle = NSDateFormatterMediumStyle;
    f.timeStyle = NSDateFormatterShortStyle;
    NSString *text = [f stringFromDate:date];
    for (NSString *day in @[@"Today", @"Tomorrow", @"Yesterday"])
        if ([text hasPrefix:day]) return [day.lowercaseString stringByAppendingString:[text substringFromIndex:day.length]];
    return text;
}

- (void)showNotices {
    _heard = YES;
    NSUserDefaults *saved = NSUserDefaults.standardUserDefaults;
    if (![saved boolForKey:@"welcomed"]) {
        [saved setBool:YES forKey:@"welcomed"];
        DHNotice([NSString stringWithFormat:@"%@ is on this Mac", _name], @"Find apps, updates and help in your Applications folder or the shield in the menu bar. Click to open it.", YES, ^{ [self show:@"home"]; });
    }
    NSMutableArray *ids = [NSMutableArray array], *fresh = [NSMutableArray array];
    for (id item in DHIs(NSArray, _status[@"notifications"])) {
        NSDictionary *n = DHIs(NSDictionary, item);
        NSString *key = DHIs(NSString, n[@"id"]);
        if (!key) continue;
        [ids addObject:key];
        if ([_seen containsObject:key]) continue;
        if ([DHDate(n[@"createdAt"]) timeIntervalSinceNow] > -24 * 3600) [fresh addObject:n];
    }
    NSSet *now = [NSSet setWithArray:ids];
    if ([now isEqualToSet:_seen]) return;
    _seen = [now mutableCopy];
    [saved setObject:ids forKey:@"seen"];
    for (NSDictionary *n in fresh.count > 3 ? [fresh subarrayWithRange:NSMakeRange(fresh.count - 3, 3)] : fresh) {
        NSString *kind = DHIs(NSString, n[@"kind"]) ?: @"";
        BOOL restart = [kind isEqualToString:@"restart"], message = [kind isEqualToString:@"message"];
        if (restart) _lastReminder = NSDate.date;
        NSString *page = restart || [kind isEqualToString:@"updates"] ? @"updates" : @"notifications";
        DHNotice(DHIs(NSString, n[@"title"]) ?: _name, DHIs(NSString, n[@"message"]) ?: @"", restart || message, ^{ [self show:page]; });
    }
}

/// The same reminders as on Windows: none while a planned time is ahead (bar one just before), every few hours on the
/// last day, and hourly once it's overdue.
- (void)remindAboutRestart {
    NSDictionary *restart = [self restart];
    NSDate *deadline = DHDate(restart[@"deadline"]), *planned = DHDate(restart[@"scheduledFor"]);
    if (!deadline || ![DHIs(NSNumber, _status[@"restartReminders"]) boolValue]) return;
    if (planned.timeIntervalSinceNow > 0) {
        if (planned.timeIntervalSinceNow > 600 || [_plannedWarning isEqualToDate:planned]) return;
        _plannedWarning = planned;
        DHNotice(@"Restarting soon", [NSString stringWithFormat:@"This Mac restarts %@, as you planned. Save your work.", When(planned)], YES, ^{ [self show:@"updates"]; });
        return;
    }
    NSTimeInterval left = deadline.timeIntervalSinceNow;
    double hours = MAX(1, [DHIs(NSNumber, restart[@"reminderHours"]) doubleValue]);
    BOOL last = left > 0 && left <= 1800 && [DHIs(NSNumber, restart[@"forceAtDeadline"]) boolValue];
    NSTimeInterval every = last ? 900 : left <= 0 ? 3600 : left <= 86400 ? hours * 3600 : 0;
    if (every == 0 || (_lastReminder && -_lastReminder.timeIntervalSinceNow < every)) return;
    _lastReminder = NSDate.date;
    if (left <= 0) DHNotice(@"Restart overdue", @"Updates are waiting for a restart. Click to restart or pick a time.", YES, ^{ [self show:@"updates"]; });
    else DHNotice(last ? @"This Mac restarts soon" : @"Restart needed", [NSString stringWithFormat:last ? @"It restarts %@. Save your work, or click to restart now." : @"Please restart by %@. Click to restart or pick a time.", When(deadline)], YES, ^{ [self show:@"updates"]; });
}

// ---------- Menus ----------

static NSMenuItem *Item(NSMenu *menu, NSString *title, id target, SEL action, NSString *key) {
    NSMenuItem *item = [menu addItemWithTitle:title action:action keyEquivalent:key];
    item.target = target;
    return item;
}

- (void)menuNeedsUpdate:(NSMenu *)menu {
    [menu removeAllItems];
    Item(menu, [@"Open " stringByAppendingString:_name], self, @selector(openPage:), @"").representedObject = @"home";
    [menu addItem:NSMenuItem.separatorItem];
    NSString *line = [self statusLine];
    Item(menu, [[line substringToIndex:1].uppercaseString stringByAppendingString:[line substringFromIndex:1]], nil, nil, @"");
    NSDate *last = DHDate(_status[@"lastCheckIn"]);
    if (last) Item(menu, [@"Last check-in: " stringByAppendingString:When(last)], nil, nil, @"");
    [menu addItem:NSMenuItem.separatorItem];
    if ([self restart]) Item(menu, @"Restart or Pick a Time…", self, @selector(openPage:), @"").representedObject = @"updates";
    Item(menu, @"Apps", self, @selector(openPage:), @"").representedObject = @"apps";
    Item(menu, @"Updates", self, @selector(openPage:), @"").representedObject = @"updates";
    Item(menu, @"Get Help", self, @selector(openPage:), @"").representedObject = @"help";
    NSDictionary *remote = DHIs(NSDictionary, _status[@"remote"]);
    if (_status && !([DHIs(NSNumber, remote[@"screen"]) boolValue] && [DHIs(NSNumber, remote[@"control"]) boolValue]))
        Item(menu, @"Set Up Remote Help…", self, @selector(setUpRemote:), @"");
    Item(menu, @"Check In Now", self, @selector(checkIn:), @"");
}

- (void)makeMainMenu {
    NSMenu *bar = [NSMenu new], *app = [NSMenu new], *edit = [[NSMenu alloc] initWithTitle:@"Edit"], *window = [[NSMenu alloc] initWithTitle:@"Window"];
    // Quitting the window leaves the menu bar icon: it's how people hear about restarts and messages.
    Item(app, @"Hide DeviceHaven", NSApp, @selector(hide:), @"h");
    Item(app, @"Quit DeviceHaven", self, @selector(closeWindow:), @"q");
    Item(edit, @"Cut", nil, @selector(cut:), @"x");
    Item(edit, @"Copy", nil, @selector(copy:), @"c");
    Item(edit, @"Paste", nil, @selector(paste:), @"v");
    Item(edit, @"Select All", nil, @selector(selectAll:), @"a");
    Item(window, @"Minimize", nil, @selector(performMiniaturize:), @"m");
    Item(window, @"Close", nil, @selector(performClose:), @"w");
    for (NSMenu *menu in @[app, edit, window]) [bar addItemWithTitle:menu.title action:nil keyEquivalent:@""].submenu = menu;
    NSApp.mainMenu = bar;
    NSApp.windowsMenu = window;
}

- (void)openPage:(NSMenuItem *)item { [self show:item.representedObject]; }
- (void)closeWindow:(id)sender { [_window close]; }
- (void)setUpRemote:(id)sender { [self ask:@{ @"action": @"setUpRemote" }]; }
- (void)checkIn:(id)sender { [self ask:@{ @"action": @"syncNow" }]; }

// ---------- The window ----------

/// Nil: whatever page it was on.
- (void)show:(NSString *)page {
    if (page) _page = page;
    if (!_window) {
        WKWebViewConfiguration *config = [WKWebViewConfiguration new];
        config.websiteDataStore = WKWebsiteDataStore.nonPersistentDataStore;
        NSString *start = [NSString stringWithFormat:@"window.DH_MODE='window';window.DH_PLATFORM='macos';window.DH_PAGE='%@';"
            "addEventListener('error',e=>webkit.messageHandlers.dh.postMessage({type:'error',text:e.message+' line '+e.lineno}));", _page];
        [config.userContentController addUserScript:[[WKUserScript alloc] initWithSource:start injectionTime:WKUserScriptInjectionTimeAtDocumentStart forMainFrameOnly:YES]];
        [config.userContentController addScriptMessageHandler:self name:@"dh"];
        _web = [[WKWebView alloc] initWithFrame:NSMakeRect(0, 0, 1060, 740) configuration:config];
        _web.navigationDelegate = self;
        _web.UIDelegate = self;
        _web.allowsLinkPreview = NO;
        _window = [[NSWindow alloc] initWithContentRect:_web.frame styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskClosable | NSWindowStyleMaskMiniaturizable | NSWindowStyleMaskResizable backing:NSBackingStoreBuffered defer:NO];
        _window.releasedWhenClosed = NO;
        _window.delegate = self;
        _window.title = _name;
        _window.contentMinSize = NSMakeSize(640, 480);
        _window.contentView = _web;
        [_window center];
        if (!_snapshots) _window.frameAutosaveName = @"Main";
        _ready = NO;
        NSString *html = [NSString stringWithContentsOfURL:[NSBundle.mainBundle URLForResource:@"portal" withExtension:@"html"] encoding:NSUTF8StringEncoding error:nil];
        [_web loadHTMLString:html ?: @"" baseURL:nil];
    } else if (page) [self send:@{ @"type": @"open", @"page": page }];
    [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
    if (_window.miniaturized) [_window deminiaturize:nil];
    [_window makeKeyAndOrderFront:nil];
    [NSApp activateIgnoringOtherApps:YES];
    [self refresh];
}

- (void)windowWillClose:(NSNotification *)notification {
    [_web.configuration.userContentController removeScriptMessageHandlerForName:@"dh"];
    _web = nil;   // its memory goes with it
    _window = nil;
    _ready = NO;
    [NSApp setActivationPolicy:NSApplicationActivationPolicyAccessory];
}

/// The page is all there is: no links to elsewhere inside the window.
- (void)webView:(WKWebView *)web decidePolicyForNavigationAction:(WKNavigationAction *)action decisionHandler:(void (^)(WKNavigationActionPolicy))decide {
    decide([action.request.URL.absoluteString isEqualToString:@"about:blank"] ? WKNavigationActionPolicyAllow : WKNavigationActionPolicyCancel);
}

- (void)webView:(WKWebView *)web didFailProvisionalNavigation:(WKNavigation *)navigation withError:(NSError *)error { NSLog(@"The page didn't open: %@", error); }
- (void)webViewWebContentProcessDidTerminate:(WKWebView *)web { [_window close]; }

- (void)send:(NSDictionary *)message {
    if (!_ready) return;
    NSData *json = [NSJSONSerialization dataWithJSONObject:message options:0 error:nil];
    if (json) [_web callAsyncJavaScript:@"window.dhReceive(JSON.parse(m))" arguments:@{ @"m": [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding] }
                                inFrame:nil inContentWorld:WKContentWorld.pageWorld completionHandler:nil];
}

- (void)sendState {
    [self send:@{ @"type": @"state", @"status": _status ?: NSNull.null, @"logo": [self logo] ?: NSNull.null, @"live": DHLive() }];
}

- (NSString *)logo {
    NSString *path = DHIs(NSString, DHIs(NSDictionary, _status[@"portal"])[@"logoPath"]);
    NSDate *time = path ? [NSFileManager.defaultManager attributesOfItemAtPath:path error:nil].fileModificationDate : nil;
    if (!time) return nil;
    if (![path isEqualToString:_logoPath] || ![time isEqualToDate:_logoTime]) {
        NSData *png = [NSData dataWithContentsOfFile:path];
        _logo = png.length && png.length <= 256 * 1024 ? [@"data:image/png;base64," stringByAppendingString:[png base64EncodedStringWithOptions:0]] : nil;
        _logoPath = path;
        _logoTime = time;
    }
    return _logo;
}

- (void)ask:(NSDictionary *)request {
    DHAsk(request, ^(NSDictionary *reply) {
        NSString *text = reply ? DHIs(NSString, reply[@"message"]) : @"DeviceHaven isn't responding. Try again in a minute.";
        if (text && self->_window) [self send:@{ @"type": @"toast", @"text": text }];
        else if (text && ![request[@"action"] isEqual:@"setUpRemote"]) DHNotice(self->_name, text, NO, nil);
        else if (text && ![DHIs(NSString, text) hasPrefix:@"Follow"]) DHNotice(self->_name, text, NO, nil);
        [self refresh];
        if ([request[@"action"] isEqual:@"syncNow"]) dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 8 * NSEC_PER_SEC), dispatch_get_main_queue(), ^{ [self refresh]; });
    });
}

// ---------- What the page asks for ----------

- (void)userContentController:(WKUserContentController *)controller didReceiveScriptMessage:(WKScriptMessage *)message {
    NSDictionary *m = DHIs(NSDictionary, message.body);
    NSString *type = DHIs(NSString, m[@"type"]) ?: @"";
    if ([type isEqualToString:@"ready"]) {
        _ready = YES;
        if (_status) [self sendState];
        _asking = NO;
        [self refresh];
    } else if ([type isEqualToString:@"error"]) NSLog(@"The page has an error: %@", DHIs(NSString, m[@"text"]));
    else if ([type isEqualToString:@"close"]) [_window close];
    else if ([type isEqualToString:@"copy"]) {
        NSString *text = DHIs(NSString, m[@"text"]);
        if (!text.length || text.length > 10000) return;
        [NSPasteboard.generalPasteboard clearContents];
        [NSPasteboard.generalPasteboard setString:text forType:NSPasteboardTypeString];
    } else if ([type isEqualToString:@"openUrl"]) {
        NSURL *url = [NSURL URLWithString:DHIs(NSString, m[@"url"]) ?: @""];
        if (url && [@[@"https", @"http", @"mailto", @"tel"] containsObject:url.scheme.lowercaseString ?: @""]) [NSWorkspace.sharedWorkspace openURL:url];
    } else if ([type isEqualToString:@"softwareUpdate"]) [NSWorkspace.sharedWorkspace openURL:[NSURL URLWithString:SoftwareUpdate]];
    else if ([type isEqualToString:@"syncNow"] || [type isEqualToString:@"setUpRemote"]) [self ask:@{ @"action": type }];
    else if ([type isEqualToString:@"installApp"]) {
        NSString *app = DHIs(NSString, m[@"id"]);
        if (app.length && app.length < 200) [self ask:@{ @"action": @"installApp", @"appId": app }];
    } else if ([type isEqualToString:@"scheduleRestart"]) {
        NSString *at = DHIs(NSString, m[@"at"]);
        if (!at) [self ask:@{ @"action": @"scheduleRestart" }];
        else if (DHDate(at)) [self ask:@{ @"action": @"scheduleRestart", @"at": at }];
    } else if ([type isEqualToString:@"restartNow"]) [self askToRestart];
}

- (void)askToRestart {
    if (!_window) return;
    BOOL locked = [DHIs(NSNumber, DHIs(NSDictionary, DHIs(NSDictionary, DHIs(NSDictionary, _status[@"portal"])[@"device"])[@"mac"])[@"fileVault"]) boolValue];
    NSAlert *alert = [NSAlert new];
    alert.messageText = @"Restart now?";
    alert.informativeText = locked ? @"Save your work first. This Mac restarts in 30 seconds. FileVault is on, so somebody has to type a password here before it comes back online."
                                   : @"Save your work first. This Mac restarts in 30 seconds.";
    [alert addButtonWithTitle:@"Restart"];
    [alert addButtonWithTitle:@"Cancel"];
    [alert beginSheetModalForWindow:_window completionHandler:^(NSModalResponse answer) {
        if (answer == NSAlertFirstButtonReturn) [self ask:@{ @"action": @"restartNow" }];
    }];
}

// ---------- The build's check ----------

- (void)takeSnapshots {
    static int seconds;
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 2 * NSEC_PER_SEC), dispatch_get_main_queue(), ^{
        // The first web page on a fresh Mac takes a while.
        if ((!self->_ready || !self->_status) && (seconds += 2) < 60) [self takeSnapshots];
        else [self takeSnapshot:@[@"home", @"apps", @"updates", @"mypc", @"help"]];
    });
}

/// Of the first page, then the rest.
- (void)takeSnapshot:(NSArray<NSString *> *)pages {
    NSString *page = pages.firstObject;
    if (!page) exit(0);
    [self send:@{ @"type": @"open", @"page": page }];
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC), dispatch_get_main_queue(), ^{
        [self->_web takeSnapshotWithConfiguration:nil completionHandler:^(NSImage *image, NSError *error) {
            NSData *png = image ? [[NSBitmapImageRep imageRepWithData:image.TIFFRepresentation] representationUsingType:NSBitmapImageFileTypePNG properties:@{}] : nil;
            if (!self->_status || !self->_ready || ![png writeToFile:[NSString stringWithFormat:@"%@/app-%@.png", self->_snapshots, page] atomically:YES]) {
                fprintf(stderr, "no picture of %s: page %s, agent %s\n", page.UTF8String, self->_ready ? "ready" : "not ready", self->_status ? "answered" : "silent");
                exit(1);
            }
            [self takeSnapshot:[pages subarrayWithRange:NSMakeRange(1, pages.count - 1)]];
        }];
    });
}

@end

int main(void) {
    @autoreleasepool {
        static DHApp *delegate;
        delegate = [DHApp new];
        NSApp = [NSApplication sharedApplication];
        NSApp.delegate = delegate;
        [NSApp run];
    }
    return 0;
}
