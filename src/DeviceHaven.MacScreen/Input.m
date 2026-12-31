#import "Screen.h"
#import <Carbon/Carbon.h>

// ---------- Mouse and keyboard ----------

static CGEventSourceRef s_source;
static CGEventFlags s_flags;
static CGPoint s_at, s_clickedAt;
static BOOL s_buttons[3];
static int64_t s_clicks = 1;
static NSTimeInterval s_clickedTime;
static int s_clickedButton = -1;
static NSMutableSet<NSNumber *> *s_keysDown;

/// Browser KeyboardEvent.code → Mac key code: the same key on the keyboard, whatever is printed on it.
static NSDictionary<NSString *, NSNumber *> *KeyCodes(void) {
    static NSDictionary *map;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        map = @{
            @"KeyA": @(kVK_ANSI_A), @"KeyB": @(kVK_ANSI_B), @"KeyC": @(kVK_ANSI_C), @"KeyD": @(kVK_ANSI_D), @"KeyE": @(kVK_ANSI_E),
            @"KeyF": @(kVK_ANSI_F), @"KeyG": @(kVK_ANSI_G), @"KeyH": @(kVK_ANSI_H), @"KeyI": @(kVK_ANSI_I), @"KeyJ": @(kVK_ANSI_J),
            @"KeyK": @(kVK_ANSI_K), @"KeyL": @(kVK_ANSI_L), @"KeyM": @(kVK_ANSI_M), @"KeyN": @(kVK_ANSI_N), @"KeyO": @(kVK_ANSI_O),
            @"KeyP": @(kVK_ANSI_P), @"KeyQ": @(kVK_ANSI_Q), @"KeyR": @(kVK_ANSI_R), @"KeyS": @(kVK_ANSI_S), @"KeyT": @(kVK_ANSI_T),
            @"KeyU": @(kVK_ANSI_U), @"KeyV": @(kVK_ANSI_V), @"KeyW": @(kVK_ANSI_W), @"KeyX": @(kVK_ANSI_X), @"KeyY": @(kVK_ANSI_Y),
            @"KeyZ": @(kVK_ANSI_Z),
            @"Digit0": @(kVK_ANSI_0), @"Digit1": @(kVK_ANSI_1), @"Digit2": @(kVK_ANSI_2), @"Digit3": @(kVK_ANSI_3), @"Digit4": @(kVK_ANSI_4),
            @"Digit5": @(kVK_ANSI_5), @"Digit6": @(kVK_ANSI_6), @"Digit7": @(kVK_ANSI_7), @"Digit8": @(kVK_ANSI_8), @"Digit9": @(kVK_ANSI_9),
            @"Numpad0": @(kVK_ANSI_Keypad0), @"Numpad1": @(kVK_ANSI_Keypad1), @"Numpad2": @(kVK_ANSI_Keypad2), @"Numpad3": @(kVK_ANSI_Keypad3),
            @"Numpad4": @(kVK_ANSI_Keypad4), @"Numpad5": @(kVK_ANSI_Keypad5), @"Numpad6": @(kVK_ANSI_Keypad6), @"Numpad7": @(kVK_ANSI_Keypad7),
            @"Numpad8": @(kVK_ANSI_Keypad8), @"Numpad9": @(kVK_ANSI_Keypad9), @"NumpadDecimal": @(kVK_ANSI_KeypadDecimal),
            @"NumpadMultiply": @(kVK_ANSI_KeypadMultiply), @"NumpadAdd": @(kVK_ANSI_KeypadPlus), @"NumpadDivide": @(kVK_ANSI_KeypadDivide),
            @"NumpadSubtract": @(kVK_ANSI_KeypadMinus), @"NumpadEnter": @(kVK_ANSI_KeypadEnter), @"NumpadEqual": @(kVK_ANSI_KeypadEquals),
            @"NumLock": @(kVK_ANSI_KeypadClear),
            @"Minus": @(kVK_ANSI_Minus), @"Equal": @(kVK_ANSI_Equal), @"BracketLeft": @(kVK_ANSI_LeftBracket), @"BracketRight": @(kVK_ANSI_RightBracket),
            @"Backslash": @(kVK_ANSI_Backslash), @"Semicolon": @(kVK_ANSI_Semicolon), @"Quote": @(kVK_ANSI_Quote), @"Backquote": @(kVK_ANSI_Grave),
            @"Comma": @(kVK_ANSI_Comma), @"Period": @(kVK_ANSI_Period), @"Slash": @(kVK_ANSI_Slash), @"IntlBackslash": @(kVK_ISO_Section),
            @"Enter": @(kVK_Return), @"Escape": @(kVK_Escape), @"Backspace": @(kVK_Delete), @"Tab": @(kVK_Tab), @"Space": @(kVK_Space),
            @"Delete": @(kVK_ForwardDelete), @"Home": @(kVK_Home), @"End": @(kVK_End), @"PageUp": @(kVK_PageUp), @"PageDown": @(kVK_PageDown),
            @"Insert": @(kVK_Help),
            @"ArrowLeft": @(kVK_LeftArrow), @"ArrowRight": @(kVK_RightArrow), @"ArrowUp": @(kVK_UpArrow), @"ArrowDown": @(kVK_DownArrow),
            @"F1": @(kVK_F1), @"F2": @(kVK_F2), @"F3": @(kVK_F3), @"F4": @(kVK_F4), @"F5": @(kVK_F5), @"F6": @(kVK_F6),
            @"F7": @(kVK_F7), @"F8": @(kVK_F8), @"F9": @(kVK_F9), @"F10": @(kVK_F10), @"F11": @(kVK_F11), @"F12": @(kVK_F12),
            @"ShiftLeft": @(kVK_Shift), @"ShiftRight": @(kVK_RightShift), @"ControlLeft": @(kVK_Control), @"ControlRight": @(kVK_RightControl),
            @"AltLeft": @(kVK_Option), @"AltRight": @(kVK_RightOption), @"MetaLeft": @(kVK_Command), @"MetaRight": @(kVK_RightCommand),
        };
    });
    return map;
}

static const CGEventFlags AllModifiers = kCGEventFlagMaskShift | kCGEventFlagMaskControl | kCGEventFlagMaskAlternate | kCGEventFlagMaskCommand | kCGEventFlagMaskAlphaShift;

static CGEventFlags ModifierOf(CGKeyCode key) {
    switch (key) {
        case kVK_Shift: case kVK_RightShift: return kCGEventFlagMaskShift;
        case kVK_Control: case kVK_RightControl: return kCGEventFlagMaskControl;
        case kVK_Option: case kVK_RightOption: return kCGEventFlagMaskAlternate;
        case kVK_Command: case kVK_RightCommand: return kCGEventFlagMaskCommand;
        default: return 0;
    }
}

static void Post(CGEventRef event) {
    if (!event) return;
    CGEventSetFlags(event, (CGEventGetFlags(event) & ~AllModifiers) | s_flags);
    CGEventPost(kCGHIDEventTap, event);
    CFRelease(event);
}

static void Mouse(CGEventType type, CGMouseButton button, int64_t clicks) {
    CGEventRef event = CGEventCreateMouseEvent(s_source, type, s_at, button);
    if (event && clicks > 0) CGEventSetIntegerValueField(event, kCGMouseEventClickState, clicks);
    Post(event);
}

static void Move(NSDictionary *m) {
    if (!m[@"x"] || !DHCaptureToDesktop(DHNumber(m[@"x"]), DHNumber(m[@"y"]), &s_at)) return;
    if (s_buttons[0]) Mouse(kCGEventLeftMouseDragged, kCGMouseButtonLeft, s_clicks);
    else if (s_buttons[1]) Mouse(kCGEventRightMouseDragged, kCGMouseButtonRight, s_clicks);
    else if (s_buttons[2]) Mouse(kCGEventOtherMouseDragged, kCGMouseButtonCenter, s_clicks);
    else Mouse(kCGEventMouseMoved, kCGMouseButtonLeft, 0);
}

static void PressButton(int button, BOOL down) {
    if (button < 0 || button > 2) return;
    static const CGEventType downs[] = { kCGEventLeftMouseDown, kCGEventRightMouseDown, kCGEventOtherMouseDown };
    static const CGEventType ups[] = { kCGEventLeftMouseUp, kCGEventRightMouseUp, kCGEventOtherMouseUp };
    if (!down && !s_buttons[button]) return;
    if (down) {
        // macOS wants to be told that a click is the second of a double click.
        NSTimeInterval now = NSProcessInfo.processInfo.systemUptime;
        BOOL again = button == s_clickedButton && now - s_clickedTime <= NSEvent.doubleClickInterval && hypot(s_at.x - s_clickedAt.x, s_at.y - s_clickedAt.y) < 5;
        s_clicks = again ? s_clicks + 1 : 1;
        s_clickedButton = button;
        s_clickedTime = now;
        s_clickedAt = s_at;
    }
    s_buttons[button] = down;
    Mouse(down ? downs[button] : ups[button], (CGMouseButton)button, s_clicks);
}

static void Key(CGKeyCode key, BOOL down) {
    CGEventFlags modifier = ModifierOf(key);
    if (modifier) s_flags = down ? s_flags | modifier : s_flags & ~modifier;
    if (down) [s_keysDown addObject:@(key)]; else [s_keysDown removeObject:@(key)];
    Post(CGEventCreateKeyboardEvent(s_source, key, down));
}

void DHInputReleaseAll(void) {
    @synchronized (KeyCodes()) {
        for (NSNumber *key in s_keysDown.copy) Key(key.unsignedShortValue, NO);
        for (int b = 0; b < 3; b++) PressButton(b, NO);
        s_flags = 0;
    }
}

void DHInputMessage(NSString *kind, NSDictionary *m) {
    @synchronized (KeyCodes()) {
        if (!s_source) {
            s_source = CGEventSourceCreate(kCGEventSourceStateHIDSystemState);
            s_keysDown = [NSMutableSet set];
        }
        if ([kind isEqualToString:@"m"]) Move(m);
        else if ([kind isEqualToString:@"b"]) {
            static const int buttons[] = { 0, 2, 1 };   // the browser's middle and right are the other way round
            Move(m);
            int b = (int)DHNumber(m[@"b"]);
            if (b >= 0 && b <= 2) PressButton(buttons[b], DHBool(m[@"d"]));
        }
        else if ([kind isEqualToString:@"w"]) {
            int lines = (int)(-MAX(-1200, MIN(1200, DHNumber(m[@"d"]))) / 40);
            Post(CGEventCreateScrollWheelEvent(s_source, kCGScrollEventUnitLine, 1, lines));
        }
        else if ([kind isEqualToString:@"k"]) {
            NSString *code = DHString(m[@"c"], 40);
            BOOL down = DHBool(m[@"d"]);
            if ([code isEqualToString:@"CapsLock"]) {
                if (down) s_flags ^= kCGEventFlagMaskAlphaShift;
                return;
            }
            NSNumber *key = KeyCodes()[code];
            if (key) Key(key.unsignedShortValue, down);
        }
        else if ([kind isEqualToString:@"clip"]) {
            NSString *text = DHString(m[@"s"], 100000);
            [NSPasteboard.generalPasteboard clearContents];
            [NSPasteboard.generalPasteboard setString:text forType:NSPasteboardTypeString];
        }
        else if ([kind isEqualToString:@"clipget"])
            DHSendJson(@{ @"t": @"clip", @"s": DHString([NSPasteboard.generalPasteboard stringForType:NSPasteboardTypeString], 100000) });
    }
}

// ---------- Files sent from the console: saved in the DeviceHaven folder in the person's home folder ----------
// (Not Downloads: macOS asks the person before an app may use that, and nobody may be there to answer.)

@interface DHIncoming : NSObject
@property NSFileHandle *handle;
@property NSString *part, *target;
@property long long size, received;
@end
@implementation DHIncoming
@end

static NSMutableDictionary<NSString *, DHIncoming *> *s_files;
static const long long MaxFileBytes = 200LL * 1024 * 1024;

static void FileFailed(NSString *fid, NSString *why) { DHSendJson(@{ @"t": @"fileerror", @"id": fid, @"message": why }); }

static void Abandon(NSString *fid) {
    DHIncoming *file = s_files[fid];
    [file.handle closeAndReturnError:nil];
    if (file) [NSFileManager.defaultManager removeItemAtPath:file.part error:nil];
    [s_files removeObjectForKey:fid];
}

static NSString *SafeName(NSString *name) {
    name = name.lastPathComponent;
    NSMutableCharacterSet *bad = [NSMutableCharacterSet characterSetWithCharactersInString:@"/:\\"];
    [bad formUnionWithCharacterSet:NSCharacterSet.controlCharacterSet];
    name = [[name componentsSeparatedByCharactersInSet:bad] componentsJoinedByString:@"_"];
    name = [name stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceCharacterSet];
    if (name.length > 120) name = [[name substringToIndex:100] stringByAppendingPathExtension:DHString(name.pathExtension, 15)] ?: [name substringToIndex:100];
    return name.length == 0 || [name hasPrefix:@"."] ? [@"file" stringByAppendingString:name] : name;
}

static void FileStart(NSString *fid, NSDictionary *m) {
    long long size = (long long)DHNumber(m[@"size"]);
    if (size > MaxFileBytes) { FileFailed(fid, @"Files up to 200 MB can be sent."); return; }
    if (size < 0) { FileFailed(fid, @"That file can't be sent."); return; }
    if (s_files.count >= 3 || s_files[fid]) { FileFailed(fid, @"Too many files at once. Wait for the others to finish."); return; }
    NSFileManager *files = NSFileManager.defaultManager;
    NSString *folder = [NSHomeDirectory() stringByAppendingPathComponent:@"DeviceHaven"];
    NSString *name = SafeName(DHString(m[@"name"], 400)), *target = [folder stringByAppendingPathComponent:name];
    for (int n = 2; [files fileExistsAtPath:target]; n++) {
        NSString *next = [NSString stringWithFormat:@"%@ (%d)", name.stringByDeletingPathExtension, n];
        target = [folder stringByAppendingPathComponent:name.pathExtension.length ? [next stringByAppendingPathExtension:name.pathExtension] : next];
    }
    DHIncoming *file = [DHIncoming new];
    file.size = size;
    file.target = target;
    file.part = [folder stringByAppendingPathComponent:[NSString stringWithFormat:@".%@.part", NSUUID.UUID.UUIDString]];
    if ([files createDirectoryAtPath:folder withIntermediateDirectories:YES attributes:nil error:nil] && [files createFileAtPath:file.part contents:nil attributes:nil])
        file.handle = [NSFileHandle fileHandleForWritingAtPath:file.part];
    if (!file.handle) { FileFailed(fid, @"The file couldn't be saved on the Mac."); return; }
    s_files[fid] = file;
}

void DHFilesMessage(NSString *kind, NSDictionary *m) {
    NSString *fid = DHString(m[@"id"], 40);
    if (!fid.length) return;
    @synchronized (KeyCodes()) {
        if (!s_files) s_files = [NSMutableDictionary dictionary];
        DHIncoming *file = s_files[fid];
        if ([kind isEqualToString:@"file"]) FileStart(fid, m);
        else if ([kind isEqualToString:@"filecancel"]) Abandon(fid);
        else if (!file) return;
        else if ([kind isEqualToString:@"chunk"]) {
            NSData *data = [[NSData alloc] initWithBase64EncodedString:DHString(m[@"d"], 16384) options:0];
            file.received += (long long)data.length;
            if (!data || file.received > file.size) { Abandon(fid); FileFailed(fid, @"The file didn't arrive in one piece."); }
            else if (![file.handle writeData:data error:nil]) { Abandon(fid); FileFailed(fid, @"The file couldn't be saved. Is the disk full?"); }
        }
        else if ([kind isEqualToString:@"fileend"]) {
            [file.handle closeAndReturnError:nil];
            if (file.received != file.size || ![NSFileManager.defaultManager moveItemAtPath:file.part toPath:file.target error:nil]) {
                Abandon(fid);
                FileFailed(fid, @"The file didn't arrive in one piece.");
                return;
            }
            [s_files removeObjectForKey:fid];
            DHSendJson(@{ @"t": @"filedone", @"id": fid, @"name": file.target.lastPathComponent });
        }
    }
}

void DHFilesAbandon(void) {
    @synchronized (KeyCodes()) { for (NSString *fid in s_files.allKeys) Abandon(fid); }
}
