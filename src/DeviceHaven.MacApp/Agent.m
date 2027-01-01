#import "App.h"
#import <IOKit/ps/IOPowerSources.h>
#import <IOKit/ps/IOPSKeys.h>
#include <mach/mach.h>
#include <sys/socket.h>
#include <sys/sysctl.h>
#include <sys/un.h>
#include <unistd.h>

static const NSUInteger MaxReply = 4 * 1024 * 1024;

static NSDictionary *Ask(NSDictionary *request) {
    NSMutableData *line = [[NSJSONSerialization dataWithJSONObject:request options:0 error:nil] mutableCopy];
    if (!line) return nil;
    [line appendBytes:"\n" length:1];
    int fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (fd < 0) return nil;
    int on = 1;
    struct timeval limit = { .tv_sec = 40 };   // opening the permission window takes a moment
    setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &on, sizeof on);
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &limit, sizeof limit);
    setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &limit, sizeof limit);
    struct sockaddr_un address = { .sun_family = AF_UNIX };
    strlcpy(address.sun_path, DH_SOCKET, sizeof address.sun_path);
    uid_t uid = (uid_t)-1;
    gid_t gid;
    NSMutableData *answer = [NSMutableData data];
    // Only the agent (root) is believed.
    if (connect(fd, (struct sockaddr *)&address, sizeof address) == 0 && getpeereid(fd, &uid, &gid) == 0 && uid == 0
        && write(fd, line.bytes, line.length) == (ssize_t)line.length) {
        uint8_t buffer[65536];
        for (;;) {
            ssize_t n = read(fd, buffer, sizeof buffer);
            if (n < 0 && errno == EINTR) continue;
            if (n <= 0 || answer.length + (NSUInteger)n > MaxReply) break;
            [answer appendBytes:buffer length:(NSUInteger)n];
        }
    }
    close(fd);
    return answer.length ? DHIs(NSDictionary, [NSJSONSerialization JSONObjectWithData:answer options:0 error:nil]) : nil;
}

void DHAsk(NSDictionary *request, void (^done)(NSDictionary *)) {
    static dispatch_queue_t queue;
    static dispatch_once_t once;
    dispatch_once(&once, ^{ queue = dispatch_queue_create("com.devicehaven.app.agent", DISPATCH_QUEUE_SERIAL); });
    dispatch_async(queue, ^{
        NSDictionary *reply = Ask(request);
        dispatch_async(dispatch_get_main_queue(), ^{ done(reply); });
    });
}

static NSNumber *MemoryUsedPercent(uint64_t total) {
    vm_statistics64_data_t v;
    mach_msg_type_number_t count = HOST_VM_INFO64_COUNT;
    if (!total || host_statistics64(mach_host_self(), HOST_VM_INFO64, (host_info64_t)&v, &count) != KERN_SUCCESS) return nil;
    // As Activity Monitor counts it: apps, wired and compressed.
    uint64_t app = v.internal_page_count > v.purgeable_count ? v.internal_page_count - v.purgeable_count : 0;
    uint64_t used = (app + v.wire_count + v.compressor_page_count) * (uint64_t)vm_kernel_page_size;
    return @(MIN(100, (int)(used * 100 / total)));
}

static NSDictionary *Battery(void) {
    CFTypeRef info = IOPSCopyPowerSourcesInfo();
    if (!info) return nil;
    NSArray *sources = CFBridgingRelease(IOPSCopyPowerSourcesList(info));
    NSDictionary *found = nil;
    for (id source in sources) {
        NSDictionary *d = (__bridge NSDictionary *)IOPSGetPowerSourceDescription(info, (__bridge CFTypeRef)source);
        if (![d[@kIOPSTypeKey] isEqual:@kIOPSInternalBatteryType] || [d[@kIOPSMaxCapacityKey] intValue] <= 0) continue;
        found = @{ @"percent": @([d[@kIOPSCurrentCapacityKey] intValue] * 100 / [d[@kIOPSMaxCapacityKey] intValue]),
                   @"charging": @([d[@kIOPSIsChargingKey] boolValue]),
                   @"pluggedIn": @([d[@kIOPSPowerSourceStateKey] isEqual:@kIOPSACPowerValue]) };
        break;
    }
    CFRelease(info);
    return found;
}

NSDictionary *DHLive(void) {
    NSMutableDictionary *live = [@{ @"user": NSUserName(), @"displayName": NSFullUserName() } mutableCopy];
    struct timeval started;
    size_t size = sizeof started;
    if (sysctlbyname("kern.boottime", &started, &size, NULL, 0) == 0) live[@"uptimeSeconds"] = @((long long)(time(NULL) - started.tv_sec));
    uint64_t total = NSProcessInfo.processInfo.physicalMemory;
    live[@"memoryTotal"] = @(total);
    live[@"memoryUsedPercent"] = MemoryUsedPercent(total);
    live[@"battery"] = Battery();
    NSArray *keys = @[NSURLVolumeTotalCapacityKey, NSURLVolumeAvailableCapacityForImportantUsageKey, NSURLVolumeAvailableCapacityKey, NSURLVolumeIsLocalKey, NSURLVolumeIsReadOnlyKey];
    NSMutableArray *disks = [NSMutableArray array];
    for (NSURL *volume in [NSFileManager.defaultManager mountedVolumeURLsIncludingResourceValuesForKeys:keys options:NSVolumeEnumerationSkipHiddenVolumes]) {
        NSDictionary *v = [volume resourceValuesForKeys:keys error:nil];
        BOOL system = [volume.path isEqualToString:@"/"];   // read-only by design; the room on it is real
        if (![v[NSURLVolumeIsLocalKey] boolValue] || (!system && [v[NSURLVolumeIsReadOnlyKey] boolValue]) || [v[NSURLVolumeTotalCapacityKey] longLongValue] <= 0) continue;
        long long room = [v[NSURLVolumeAvailableCapacityForImportantUsageKey] longLongValue];
        if (room <= 0) room = [v[NSURLVolumeAvailableCapacityKey] longLongValue];
        [disks addObject:@{ @"name": volume.path, @"sizeBytes": v[NSURLVolumeTotalCapacityKey], @"freeBytes": @(room) }];
    }
    live[@"disks"] = disks;
    return live;
}

NSDate *DHDate(id text) {
    NSString *s = DHIs(NSString, text);
    if (!s) return nil;
    s = [s stringByReplacingOccurrencesOfString:@"\\.\\d+" withString:@"" options:NSRegularExpressionSearch range:NSMakeRange(0, s.length)];
    return [[NSISO8601DateFormatter new] dateFromString:s];
}
