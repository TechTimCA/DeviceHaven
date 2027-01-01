#import "Screen.h"
#import <ApplicationServices/ApplicationServices.h>
#import <IOKit/pwr_mgt/IOPMLib.h>
#include <signal.h>
#include <unistd.h>

static NSString *s_admin = @"Your IT person";
static BOOL s_viewOnly = YES, s_begun, s_controlTold;

static BOOL Locked(void) {
    NSDictionary *session = CFBridgingRelease(CGSessionCopyCurrentDictionary());
    return DHBool(session[@"CGSSessionScreenIsLocked"]);
}

/// Whether the mouse and keyboard may be used. Right after starting, macOS can say no before it says yes.
static BOOL MayControl(BOOL patient) {
    for (int i = 0; ; i++) {
        BOOL accessibility = AXIsProcessTrusted(), events = CGPreflightPostEventAccess();
        if (patient && (accessibility || events || i == 10)) NSLog(@"Mouse and keyboard: accessibility %d, events %d, after %d tries", accessibility, events, i + 1);
        if (accessibility || events) return YES;
        if (!patient || i == 10) return NO;
        usleep(150000);
    }
}

void DHSendState(BOOL screen, BOOL control) {
    DHSendJson(@{ @"t": @"state", @"screen": @(screen), @"control": @(control), @"locked": @(Locked()) });
}

void DHFinish(void) {
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        DHInputReleaseAll();
        DHFilesAbandon();
        DHDisconnect();
        dispatch_async(dispatch_get_main_queue(), ^{ if (!DHGuideShowing()) exit(0); });
    });
}

static void Begin(BOOL viewOnly) {
    s_viewOnly = viewOnly;
    s_begun = YES;
    // Wakes the display, and keeps it on while someone is watching.
    static IOPMAssertionID wake, stay;
    IOPMAssertionDeclareUserActivity(CFSTR("DeviceHaven remote screen"), kIOPMUserActiveLocal, &wake);
    IOPMAssertionCreateWithName(kIOPMAssertionTypePreventUserIdleDisplaySleep, kIOPMAssertionLevelOn, CFSTR("DeviceHaven remote screen"), &stay);
    dispatch_async(dispatch_get_main_queue(), ^{ DHShowBanner(s_admin, viewOnly); });
    if (!viewOnly && !MayControl(NO))
        dispatch_async(dispatch_get_main_queue(), ^{ AXIsProcessTrustedWithOptions((__bridge CFDictionaryRef)@{ (__bridge NSString *)kAXTrustedCheckOptionPrompt: @YES }); });
    DHCaptureStart(viewOnly);
}

static void Message(NSDictionary *m) {
    NSString *t = DHString(m[@"t"], 20);
    if ([t isEqualToString:@"start"]) {
        if (DHString(m[@"admin"], 80).length) s_admin = DHString(m[@"admin"], 80);
        DHSendState(CGPreflightScreenCaptureAccess(), MayControl(YES));
    }
    else if ([t isEqualToString:@"guide"]) dispatch_async(dispatch_get_main_queue(), ^{ DHShowGuide(s_admin); });
    else if ([t isEqualToString:@"ask"]) {
        BOOL viewOnly = DHBool(m[@"viewOnly"]);
        dispatch_async(dispatch_get_main_queue(), ^{
            DHAskPerson(s_admin, viewOnly, ^(BOOL allow) {
                dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{ DHSendJson(@{ @"t": @"answer", @"allow": @(allow) }); });
            });
        });
    }
    else if ([t isEqualToString:@"begin"] && !s_begun) Begin(!m[@"viewOnly"] || DHBool(m[@"viewOnly"]));
    else if ([t isEqualToString:@"end"]) DHFinish();
    else if (!s_begun) return;   // nothing else before the person, or the group's settings, said yes
    else if ([t isEqualToString:@"caps"]) DHCaptureCaps((int)DHNumber(m[@"v"]));
    else if ([t isEqualToString:@"ack"]) DHCaptureAck();
    else if ([t isEqualToString:@"monitor"]) DHCaptureMonitor((NSInteger)DHNumber(m[@"i"]));
    else if ([t isEqualToString:@"chat"]) {
        NSString *text = DHString(m[@"s"], 1000);
        if (text.length) dispatch_async(dispatch_get_main_queue(), ^{ DHShowChat(s_admin, text); });
    }
    else if (s_viewOnly) return;
    else if ([@[@"file", @"chunk", @"fileend", @"filecancel"] containsObject:t]) DHFilesMessage(t, m);
    else {
        if ([@[@"b", @"k"] containsObject:t] && !s_controlTold && !MayControl(NO)) {
            s_controlTold = YES;
            DHSendJson(@{ @"t": @"note", @"s": @"The Mac hasn't allowed the mouse and keyboard yet. On the Mac: System Settings > Privacy & Security > Accessibility, switch on DeviceHaven Remote Screen. It works at once." });
        }
        DHInputMessage(t, m);
    }
}

int main(int argc, const char *argv[]) {
    @autoreleasepool {
        // What macOS allows right now: 1 = see the screen, 2 = mouse and keyboard. A running app doesn't always notice
        // a change, so the permission window asks a fresh copy of the app.
        if (argc > 1 && strcmp(argv[1], "--check") == 0)
            return (CGPreflightScreenCaptureAccess() ? 1 : 0) | (MayControl(YES) ? 2 : 0);
        signal(SIGPIPE, SIG_IGN);
        if (!DHConnect()) return 64;   // opened by hand: there's nothing to do without the agent
        [NSApplication sharedApplication];
        NSApp.activationPolicy = NSApplicationActivationPolicyAccessory;
        [NSNotificationCenter.defaultCenter addObserverForName:NSApplicationDidChangeScreenParametersNotification object:nil queue:nil
                                                    usingBlock:^(NSNotification *n) { DHCaptureDisplaysChanged(); }];
        NSThread *reader = [[NSThread alloc] initWithBlock:^{
            for (;;) {
                @autoreleasepool {
                    uint8_t kind;
                    NSData *data;
                    if (!DHReadFrame(&kind, &data)) break;
                    if (kind != DHText) continue;
                    id m = [NSJSONSerialization JSONObjectWithData:data options:0 error:nil];
                    if ([m isKindOfClass:NSDictionary.class]) Message(m);
                }
            }
            DHFinish();
        }];
        reader.qualityOfService = NSQualityOfServiceUserInteractive;
        [reader start];
        [NSApp run];
    }
    return 0;
}
