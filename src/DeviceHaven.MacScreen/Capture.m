#import "Screen.h"
#import <CoreMedia/CoreMedia.h>
#import <ImageIO/ImageIO.h>
#import <ScreenCaptureKit/ScreenCaptureKit.h>
#import <VideoToolbox/VideoToolbox.h>
#include <pthread.h>
#include <stdatomic.h>
#include <zlib.h>

// The same picture protocol as the Windows app (RemoteProtocol and RemoteVideo in DeviceHaven.Shared, and
// RemoteSession in DeviceHaven.Tray): what moves goes as H.264, small changes and anything that stopped moving as exact
// pixels, and the console says when it has drawn each message so a slow connection gets fewer pictures, not a delay.

enum { Tile = 64, SmallChangeTiles = 6, SharpenPerBatch = 160, SharpenAfterMs = 300, InFlight = 3, FrameMs = 33, MaxBatchBytes = 4 * 1024 * 1024 };
static const long long HalfSizeAbovePixels = 2560LL * 1600;
static const int MinBitrate = 600000;

static BOOL s_viewOnly;
static _Atomic int s_caps;
static _Atomic BOOL s_resync, s_reload;
static _Atomic NSInteger s_wantMonitor;
static dispatch_semaphore_t s_credits;
static _Atomic int s_creditCount;
static uint32_t s_frame;

static pthread_mutex_t s_viewLock = PTHREAD_MUTEX_INITIALIZER;
static CGRect s_viewFrame;       // the shown display on the desktop, in points
static int s_viewWidth, s_viewHeight;   // the same in pixels, as the console sees it

static int64_t NowMs(void) { return (int64_t)(NSProcessInfo.processInfo.systemUptime * 1000); }

BOOL DHCaptureToDesktop(double x, double y, CGPoint *point) {
    pthread_mutex_lock(&s_viewLock);
    BOOL known = s_viewWidth > 0 && s_viewHeight > 0;
    if (known) {
        x = MAX(0, MIN(s_viewWidth - 1, x));
        y = MAX(0, MIN(s_viewHeight - 1, y));
        *point = CGPointMake(s_viewFrame.origin.x + x * s_viewFrame.size.width / s_viewWidth, s_viewFrame.origin.y + y * s_viewFrame.size.height / s_viewHeight);
    }
    pthread_mutex_unlock(&s_viewLock);
    return known;
}

// ---------- Credits: messages the console hasn't drawn yet ----------

static void ReturnCredit(void) {
    int had = atomic_load(&s_creditCount);
    while (had < InFlight)
        if (atomic_compare_exchange_weak(&s_creditCount, &had, had + 1)) { dispatch_semaphore_signal(s_credits); return; }
}

/// Waits (a second at most) until the console has room for another message.
static BOOL TakeCredit(void) {
    static int waits;
    if (dispatch_semaphore_wait(s_credits, dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC)) == 0) {
        atomic_fetch_sub(&s_creditCount, 1);
        waits = 0;
        return YES;
    }
    // Five seconds with no answer: assume the answers went astray rather than stop for good.
    if (++waits >= 5) { waits = 0; for (int i = 0; i < InFlight; i++) ReturnCredit(); }
    return NO;
}

void DHCaptureAck(void) { if (s_credits) ReturnCredit(); }
void DHCaptureMonitor(NSInteger index) { atomic_store(&s_wantMonitor, index); }

/// Where the displays are and how big. macOS also says "changed" when nothing about them did.
static uint64_t DisplaysNow(void) {
    CGDirectDisplayID ids[16];
    uint32_t count = 0;
    uint64_t sum = 14695981039346656037ULL;
    if (CGGetActiveDisplayList(16, ids, &count) != kCGErrorSuccess) return 0;
    for (uint32_t i = 0; i < count; i++) {
        CGRect at = CGDisplayBounds(ids[i]);
        CGDisplayModeRef mode = CGDisplayCopyDisplayMode(ids[i]);
        int64_t facts[] = { ids[i], (int64_t)at.origin.x, (int64_t)at.origin.y, (int64_t)at.size.width, (int64_t)at.size.height, mode ? (int64_t)CGDisplayModeGetPixelWidth(mode) : 0 };
        if (mode) CGDisplayModeRelease(mode);
        for (size_t f = 0; f < sizeof facts / sizeof *facts; f++) sum = (sum ^ (uint64_t)facts[f]) * 1099511628211ULL;
    }
    return sum;
}

static _Atomic uint64_t s_displays;
void DHCaptureDisplaysChanged(void) { if (DisplaysNow() != atomic_load(&s_displays)) atomic_store(&s_reload, YES); }

void DHCaptureCaps(int version) {
    if (!s_credits) return;
    atomic_store(&s_caps, version);
    for (int i = 0; i < InFlight; i++) ReturnCredit();
    atomic_store(&s_resync, YES);   // sending caps again also asks for a key frame
}

// ---------- What ScreenCaptureKit gives us: always the newest picture ----------

@interface DHStream : NSObject <SCStreamOutput, SCStreamDelegate>
@property SCStream *stream;
@property (atomic) NSError *stopped;
@end

@implementation DHStream {
    pthread_mutex_t _lock;
    pthread_cond_t _arrived;
    CVPixelBufferRef _latest;
}

- (instancetype)init {
    if ((self = [super init])) { pthread_mutex_init(&_lock, NULL); pthread_cond_init(&_arrived, NULL); }
    return self;
}

- (void)dealloc { if (_latest) CVPixelBufferRelease(_latest); }

- (void)stream:(SCStream *)stream didOutputSampleBuffer:(CMSampleBufferRef)sample ofType:(SCStreamOutputType)type {
    if (type != SCStreamOutputTypeScreen || !CMSampleBufferIsValid(sample)) return;
    NSArray *all = (__bridge NSArray *)CMSampleBufferGetSampleAttachmentsArray(sample, NO);
    NSDictionary *info = all.firstObject;
    if ([info[SCStreamFrameInfoStatus] integerValue] != SCFrameStatusComplete) return;   // nothing new on the screen
    CVPixelBufferRef picture = CMSampleBufferGetImageBuffer(sample);
    if (!picture) return;
    pthread_mutex_lock(&_lock);
    if (_latest) CVPixelBufferRelease(_latest);
    _latest = CVPixelBufferRetain(picture);
    pthread_cond_signal(&_arrived);
    pthread_mutex_unlock(&_lock);
}

- (void)stream:(SCStream *)stream didStopWithError:(NSError *)error {
    self.stopped = error;
    pthread_mutex_lock(&_lock);
    pthread_cond_signal(&_arrived);
    pthread_mutex_unlock(&_lock);
}

/// The newest picture since the last call, waiting up to `ms` for one. The caller releases it.
- (CVPixelBufferRef)takeWithin:(int)ms CF_RETURNS_RETAINED {
    struct timespec wait = { ms / 1000, (ms % 1000) * 1000000L };
    pthread_mutex_lock(&_lock);
    if (!_latest && ms > 0) pthread_cond_timedwait_relative_np(&_arrived, &_lock, &wait);
    CVPixelBufferRef picture = _latest;
    _latest = NULL;
    pthread_mutex_unlock(&_lock);
    return picture;
}

- (void)stop {
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    [self.stream stopCaptureWithCompletionHandler:^(NSError *error) { dispatch_semaphore_signal(done); }];
    dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, 3 * NSEC_PER_SEC));
}
@end

// ---------- H.264 ----------

@interface DHVideo : NSObject
@property (readonly) int width, height;
@property (readonly) BOOL hardware;
@property BOOL forceKey;
@property int waits;
@property BOOL sent;
@end

@implementation DHVideo {
    VTCompressionSessionRef _session;
    VTPixelTransferSessionRef _transfer;
    int _bitrate, _start;
    int64_t _window, _count;
}

- (instancetype)initForWidth:(int)width height:(int)height {
    if (!(self = [super init])) return nil;
    int scale = (long long)width * height > HalfSizeAbovePixels || width > 4096 || height > 2304 ? 2 : 1;
    _width = ((width + scale - 1) / scale + 1) & ~1;
    _height = ((height + scale - 1) / scale + 1) & ~1;
    _forceKey = YES;
    _window = NowMs();
    NSDictionary *pictures = @{ (id)kCVPixelBufferPixelFormatTypeKey: @(kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange),
                                (id)kCVPixelBufferWidthKey: @(_width), (id)kCVPixelBufferHeightKey: @(_height), (id)kCVPixelBufferIOSurfacePropertiesKey: @{} };
    if (VTCompressionSessionCreate(NULL, _width, _height, kCMVideoCodecType_H264, NULL, (__bridge CFDictionaryRef)pictures, NULL, NULL, NULL, &_session) != noErr
        || VTPixelTransferSessionCreate(NULL, &_transfer) != noErr) return nil;
    // Bits per second for a comfortable picture at this size, as on Windows: about a tenth of a bit per pixel at 30 a second.
    _start = _bitrate = (int)MAX(1500000, MIN(12000000, (long long)_width * _height * 3));
    VTSessionSetProperty(_session, kVTCompressionPropertyKey_RealTime, kCFBooleanTrue);
    VTSessionSetProperty(_session, kVTCompressionPropertyKey_AllowFrameReordering, kCFBooleanFalse);
    VTSessionSetProperty(_session, kVTCompressionPropertyKey_ProfileLevel, kVTProfileLevel_H264_Main_AutoLevel);
    VTSessionSetProperty(_session, kVTCompressionPropertyKey_ExpectedFrameRate, (__bridge CFNumberRef)@30);
    VTSessionSetProperty(_session, kVTCompressionPropertyKey_MaxKeyFrameInterval, (__bridge CFNumberRef)@36000);
    VTSessionSetProperty(_session, kVTCompressionPropertyKey_AverageBitRate, (__bridge CFNumberRef)@(_bitrate));
    VTSessionSetProperty(_session, kVTCompressionPropertyKey_ColorPrimaries, kCMFormatDescriptionColorPrimaries_ITU_R_709_2);
    VTSessionSetProperty(_session, kVTCompressionPropertyKey_TransferFunction, kCMFormatDescriptionTransferFunction_ITU_R_709_2);
    VTSessionSetProperty(_session, kVTCompressionPropertyKey_YCbCrMatrix, kCMFormatDescriptionYCbCrMatrix_ITU_R_709_2);
    VTSessionSetProperty(_transfer, kVTPixelTransferPropertyKey_DestinationYCbCrMatrix, kCVImageBufferYCbCrMatrix_ITU_R_709_2);
    VTSessionSetProperty(_transfer, kVTPixelTransferPropertyKey_ScalingMode, kVTScalingMode_Normal);
    if (VTCompressionSessionPrepareToEncodeFrames(_session) != noErr) return nil;
    CFBooleanRef hardware = NULL;
    if (VTSessionCopyProperty(_session, kVTCompressionPropertyKey_UsingHardwareAcceleratedVideoEncoder, NULL, &hardware) == noErr && hardware) {
        _hardware = CFBooleanGetValue(hardware);
        CFRelease(hardware);
    }
    return self;
}

- (void)dealloc {
    if (_session) { VTCompressionSessionInvalidate(_session); CFRelease(_session); }
    if (_transfer) { VTPixelTransferSessionInvalidate(_transfer); CFRelease(_transfer); }
}

/// Once a second: a third less when the console fell behind, a bit more when it kept up.
- (void)adjustBitrate {
    if (NowMs() - _window < 1000) return;
    int now = _bitrate;
    if (self.waits >= 3) now = MAX(MinBitrate, now / 10 * 7);
    else if (self.waits == 0 && self.sent) now = (int)MIN(_start * 2LL, now * 23LL / 20);
    if (now != _bitrate) {
        _bitrate = now;
        VTSessionSetProperty(_session, kVTCompressionPropertyKey_AverageBitRate, (__bridge CFNumberRef)@(now));
    }
    _window = NowMs();
    self.waits = 0;
    self.sent = NO;
}

static const uint8_t StartCode[] = { 0, 0, 0, 1 };

/// One picture as an Annex B access unit, with SPS and PPS before a key frame. Nil when it can't be made.
- (NSData *)encode:(CVPixelBufferRef)source key:(BOOL *)key {
    CVPixelBufferPoolRef pool = VTCompressionSessionGetPixelBufferPool(_session);
    CVPixelBufferRef picture = NULL;
    if (!pool || CVPixelBufferPoolCreatePixelBuffer(NULL, pool, &picture) != kCVReturnSuccess) return nil;
    __block NSMutableData *out = nil;
    __block BOOL isKey = NO;
    if (VTPixelTransferSessionTransferImage(_transfer, source, picture) == noErr) {
        NSDictionary *options = self.forceKey ? @{ (id)kVTEncodeFrameOptionKey_ForceKeyFrame: @YES } : nil;
        CMTime at = CMTimeMake(_count++, 30);
        OSStatus status = VTCompressionSessionEncodeFrameWithOutputHandler(_session, picture, at, kCMTimeInvalid, (__bridge CFDictionaryRef)options, NULL,
            ^(OSStatus result, VTEncodeInfoFlags flags, CMSampleBufferRef sample) {
                if (result != noErr || !sample || (flags & kVTEncodeInfo_FrameDropped)) return;
                NSArray *all = (__bridge NSArray *)CMSampleBufferGetSampleAttachmentsArray(sample, NO);
                NSDictionary *info = all.firstObject;
                isKey = ![info[(id)kCMSampleAttachmentKey_NotSync] boolValue];
                NSMutableData *bytes = [NSMutableData data];
                CMFormatDescriptionRef format = CMSampleBufferGetFormatDescription(sample);
                int lengthBytes = 4;
                size_t sets = 0;
                CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, 0, NULL, NULL, &sets, &lengthBytes);
                if (isKey) for (size_t i = 0; i < sets; i++) {
                    const uint8_t *set;
                    size_t size;
                    if (CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, i, &set, &size, NULL, NULL) != noErr) return;
                    [bytes appendBytes:StartCode length:4];
                    [bytes appendBytes:set length:size];
                }
                CMBlockBufferRef block = CMSampleBufferGetDataBuffer(sample);
                NSMutableData *units = [NSMutableData dataWithLength:block ? CMBlockBufferGetDataLength(block) : 0];
                if (!units.length || CMBlockBufferCopyDataBytes(block, 0, units.length, units.mutableBytes) != noErr) return;
                const uint8_t *p = units.bytes, *end = p + units.length;
                while (end - p > lengthBytes) {
                    size_t size = 0;
                    for (int i = 0; i < lengthBytes; i++) size = size << 8 | p[i];
                    p += lengthBytes;
                    if (size > (size_t)(end - p)) return;
                    [bytes appendBytes:StartCode length:4];
                    [bytes appendBytes:p length:size];
                    p += size;
                }
                out = bytes;
            });
        if (status == noErr) VTCompressionSessionCompleteFrames(_session, at);
    }
    CVPixelBufferRelease(picture);
    *key = isKey;
    return out;
}
@end

// ---------- Exact pixels and JPEG ----------

static void Put16(uint8_t *p, int v) { p[0] = (uint8_t)v; p[1] = (uint8_t)(v >> 8); }
static void Put32(uint8_t *p, uint32_t v) { p[0] = (uint8_t)v; p[1] = (uint8_t)(v >> 8); p[2] = (uint8_t)(v >> 16); p[3] = (uint8_t)(v >> 24); }

/// Exact pixels as RGBA (what the browser draws), raw-deflated.
static NSData *Lossless(const uint8_t *topLeft, int w, int h, size_t stride) {
    static uint32_t *pixels;
    static size_t room;
    size_t count = (size_t)w * (size_t)h;
    if (room < count) { free(pixels); pixels = malloc(count * 4); room = count; }
    uint32_t *to = pixels;
    for (int row = 0; row < h; row++) {
        const uint32_t *from = (const uint32_t *)(const void *)(topLeft + (size_t)row * stride);
        for (int col = 0; col < w; col++) {
            uint32_t v = from[col];   // BGRA in memory = 0xAARRGGBB
            *to++ = 0xFF000000u | (v & 0x0000FF00u) | ((v >> 16) & 0xFFu) | ((v & 0xFFu) << 16);
        }
    }
    z_stream z = { 0 };
    if (deflateInit2(&z, Z_BEST_SPEED, Z_DEFLATED, -15, 8, Z_DEFAULT_STRATEGY) != Z_OK) return nil;
    NSMutableData *out = [NSMutableData dataWithLength:deflateBound(&z, count * 4)];
    z.next_in = (Bytef *)pixels;
    z.avail_in = (uInt)(count * 4);
    z.next_out = out.mutableBytes;
    z.avail_out = (uInt)out.length;
    int result = deflate(&z, Z_FINISH);
    out.length = z.total_out;
    deflateEnd(&z);
    return result == Z_STREAM_END ? out : nil;
}

static NSData *Jpeg(const uint8_t *topLeft, int w, int h, size_t stride) {
    static CGColorSpaceRef space;
    if (!space) space = CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
    CGContextRef context = CGBitmapContextCreate((void *)topLeft, (size_t)w, (size_t)h, 8, stride, space, (uint32_t)kCGImageAlphaNoneSkipFirst | (uint32_t)kCGBitmapByteOrder32Little);
    CGImageRef image = context ? CGBitmapContextCreateImage(context) : NULL;
    NSMutableData *out = [NSMutableData data];
    CGImageDestinationRef target = image ? CGImageDestinationCreateWithData((__bridge CFMutableDataRef)out, CFSTR("public.jpeg"), 1, NULL) : NULL;
    BOOL ok = NO;
    if (target) {
        CGImageDestinationAddImage(target, image, (__bridge CFDictionaryRef)@{ (id)kCGImageDestinationLossyCompressionQuality: @0.7 });
        ok = CGImageDestinationFinalize(target);
        CFRelease(target);
    }
    if (image) CGImageRelease(image);
    if (context) CGContextRelease(context);
    return ok ? out : nil;
}

/// Collects the areas of one picture into messages of at most a few MB each.
@interface DHBatch : NSObject
@property BOOL sentAny;
@end

@implementation DHBatch {
    NSMutableData *_bytes;
    int _count;
}

/// Adds one area; YES when it went as JPEG, so it still has to be sharpened.
- (BOOL)add:(const uint8_t *)topLeft x:(int)x y:(int)y w:(int)w h:(int)h stride:(size_t)stride jpeg:(BOOL)jpeg {
    NSData *data = jpeg ? Jpeg(topLeft, w, h, stride) : nil;
    BOOL wasJpeg = data != nil;
    if (!data) data = Lossless(topLeft, w, h, stride);
    if (!data) return YES;   // try again later
    if (!_bytes) _bytes = [NSMutableData dataWithLength:7];
    uint8_t rect[13];
    Put16(rect, x); Put16(rect + 2, y); Put16(rect + 4, w); Put16(rect + 6, h);
    rect[8] = wasJpeg ? 1 : 0;
    Put32(rect + 9, (uint32_t)data.length);
    [_bytes appendBytes:rect length:sizeof rect];
    [_bytes appendData:data];
    if (++_count >= 60000 || _bytes.length >= MaxBatchBytes) [self flush];
    return wasJpeg;
}

- (void)flush {
    if (!_bytes) return;
    uint8_t *header = _bytes.mutableBytes;
    header[0] = 2;
    Put32(header + 1, ++s_frame);
    Put16(header + 5, _count);
    DHSendData(_bytes);
    _bytes = nil;
    _count = 0;
    self.sentAny = YES;
}
@end

// ---------- One display, until another is chosen or the session ends ----------

typedef struct { int width, height, tilesX, tilesY; uint8_t *previous; BOOL *changed, *blurry; int64_t *changedAt; } View;

static void SendVideoNote(DHVideo *video) {
    static NSString *told;
    NSString *now = video ? (video.hardware ? @"hw" : @"sw") : @"off";
    if ([now isEqualToString:told]) return;
    told = now;
    DHSendJson(video ? @{ @"t": @"video", @"on": @YES, @"hw": @(video.hardware), @"name": @"VideoToolbox" } : @{ @"t": @"video", @"on": @NO, @"why": @"VideoToolbox" });
}

/// Sends the changed areas as one H.264 picture. NO when that didn't work.
static BOOL SendVideo(CVPixelBufferRef picture, View *v, DHVideo *video) {
    BOOL key = NO;
    NSData *data = [video encode:picture key:&key];
    if (!data || (video.forceKey && !key)) return NO;
    video.forceKey = NO;
    // Runs of changed tiles in a row, joined with the same run in the rows below.
    NSMutableData *areas = [NSMutableData data];
    int count = 0;
    int *runs = calloc((size_t)v->tilesX * 3 + 3, sizeof(int)), open = 0;   // start, end, first row of each open run
    for (int ty = 0; ty <= v->tilesY; ty++) {
        int next[v->tilesX * 3 + 3], found = 0;
        for (int tx = 0; ty < v->tilesY && tx < v->tilesX; tx++) {
            if (!v->changed[ty * v->tilesX + tx]) continue;
            int start = tx;
            while (tx < v->tilesX && v->changed[ty * v->tilesX + tx]) tx++;
            next[found * 3] = start; next[found * 3 + 1] = tx; next[found * 3 + 2] = ty;
            found++;
        }
        for (int r = 0; r < open; r++) {
            BOOL carries = NO;
            for (int n = 0; n < found && !carries; n++)
                if (next[n * 3] == runs[r * 3] && next[n * 3 + 1] == runs[r * 3 + 1]) { next[n * 3 + 2] = runs[r * 3 + 2]; carries = YES; }
            if (carries) continue;
            int x = runs[r * 3] * Tile, y = runs[r * 3 + 2] * Tile;
            uint8_t area[8];
            Put16(area, x); Put16(area + 2, y);
            Put16(area + 4, MIN(runs[r * 3 + 1] * Tile, v->width) - x); Put16(area + 6, MIN(ty * Tile, v->height) - y);
            [areas appendBytes:area length:8];
            count++;
        }
        memcpy(runs, next, sizeof(int) * (size_t)found * 3);
        open = found;
    }
    free(runs);
    uint8_t header[12] = { 3 };
    Put32(header + 1, ++s_frame);
    header[5] = key ? 1 : 0;
    Put16(header + 6, video.width); Put16(header + 8, video.height); Put16(header + 10, count);
    NSMutableData *message = [NSMutableData dataWithBytes:header length:sizeof header];
    [message appendData:areas];
    [message appendData:data];
    DHSendData(message);
    video.sent = YES;
    return YES;
}

/// Finds what changed and sends it. NO when nothing had to be sent.
static BOOL SendChanges(CVPixelBufferRef picture, BOOL isNew, BOOL everything, View *v, DHVideo *__strong *video, BOOL *videoBroken) {
    CVPixelBufferLockBaseAddress(picture, kCVPixelBufferLock_ReadOnly);
    const uint8_t *bits = CVPixelBufferGetBaseAddress(picture);
    size_t stride = CVPixelBufferGetBytesPerRow(picture), packed = (size_t)v->width * 4;
    int64_t now = NowMs();
    int count = 0;
    memset(v->changed, 0, sizeof(BOOL) * (size_t)(v->tilesX * v->tilesY));
    if (isNew || everything) for (int ty = 0; ty < v->tilesY; ty++) {
        int y = ty * Tile, h = MIN(Tile, v->height - y);
        for (int tx = 0; tx < v->tilesX; tx++) {
            int x = tx * Tile, i = ty * v->tilesX + tx;
            size_t row = (size_t)MIN(Tile, v->width - x) * 4;
            BOOL differs = everything;
            for (int r = 0; r < h && !differs; r++)
                differs = memcmp(bits + (size_t)(y + r) * stride + x * 4, v->previous + (size_t)(y + r) * packed + x * 4, row) != 0;
            if (!differs) continue;
            for (int r = 0; r < h; r++) memcpy(v->previous + (size_t)(y + r) * packed + x * 4, bits + (size_t)(y + r) * stride + x * 4, row);
            v->changed[i] = YES;
            v->changedAt[i] = now;
            count++;
        }
    }
    // Small changes go exactly; bigger ones as video (or JPEG), sharpened once they stop.
    BOOL byVideo = NO;
    if (*video && count > SmallChangeTiles) {
        byVideo = SendVideo(picture, v, *video);
        if (!byVideo) {
            // A fresh encoder always starts with a key frame. If that doesn't work either: pictures for this session.
            *video = [[DHVideo alloc] initForWidth:v->width height:v->height];
            byVideo = *video && SendVideo(picture, v, *video);
            if (!byVideo) { *video = nil; *videoBroken = YES; }
        }
        SendVideoNote(*video);
        if (byVideo) for (int i = 0; i < v->tilesX * v->tilesY; i++) if (v->changed[i]) v->blurry[i] = YES;
    }
    DHBatch *batch = [DHBatch new];
    int budget = SharpenPerBatch;
    for (int ty = 0; ty < v->tilesY; ty++) {
        int y = ty * Tile, h = MIN(Tile, v->height - y);
        BOOL *changed = v->changed + ty * v->tilesX, *blurry = v->blurry + ty * v->tilesX;
        int64_t *at = v->changedAt + ty * v->tilesX;
        for (int pass = 0; pass < 2; pass++) {
            #define WANTED(k) (pass == 0 ? changed[k] && !byVideo : !changed[k] && blurry[k] && now - at[k] >= SharpenAfterMs && budget > 0)
            for (int tx = 0; tx < v->tilesX;) {
                if (!WANTED(tx)) { tx++; continue; }
                int start = tx;
                while (tx < v->tilesX && WANTED(tx)) { if (pass == 1) budget--; tx++; }
                int x = start * Tile, w = MIN(tx * Tile, v->width) - x;
                BOOL jpeg = [batch add:bits + (size_t)y * stride + x * 4 x:x y:y w:w h:h stride:stride jpeg:pass == 0 && count > SmallChangeTiles];
                for (int k = start; k < tx; k++) blurry[k] = jpeg;
            }
            #undef WANTED
        }
    }
    [batch flush];
    CVPixelBufferUnlockBaseAddress(picture, kCVPixelBufferLock_ReadOnly);
    return batch.sentAny || byVideo;
}

static BOOL SendCursor(void) {
    static int lastX = -1, lastY = -1, lastShown = -1;
    CGEventRef event = CGEventCreate(NULL);
    CGPoint at = event ? CGEventGetLocation(event) : CGPointZero;
    if (event) CFRelease(event);
    CGRect f = s_viewFrame;   // only this thread changes it
    int x = (int)((at.x - f.origin.x) * s_viewWidth / f.size.width), y = (int)((at.y - f.origin.y) * s_viewHeight / f.size.height);
    int shown = CGRectContainsPoint(f, at);
    if (x == lastX && y == lastY && shown == lastShown) return NO;
    lastX = x; lastY = y; lastShown = shown;
    DHSendJson(@{ @"t": @"cur", @"x": @(x), @"y": @(y), @"s": shown ? @"default" : @"none" });
    return YES;
}

static NSArray<SCDisplay *> *Displays(NSError **error) {
    __block SCShareableContent *content = nil;
    __block NSError *problem = nil;
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    [SCShareableContent getShareableContentWithCompletionHandler:^(SCShareableContent *found, NSError *failed) {
        content = found;
        problem = failed;
        dispatch_semaphore_signal(done);
    }];
    if (dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, 20 * NSEC_PER_SEC)) != 0) return @[];
    *error = problem;
    return [content.displays sortedArrayUsingComparator:^NSComparisonResult(SCDisplay *a, SCDisplay *b) {
        return a.frame.origin.x != b.frame.origin.x ? (a.frame.origin.x < b.frame.origin.x ? NSOrderedAscending : NSOrderedDescending)
            : a.frame.origin.y < b.frame.origin.y ? NSOrderedAscending : NSOrderedDescending;
    }] ?: @[];
}

static void PixelSize(SCDisplay *display, int *width, int *height) {
    SCContentFilter *filter = [[SCContentFilter alloc] initWithDisplay:display excludingWindows:@[]];
    float scale = filter.pointPixelScale > 0 ? filter.pointPixelScale : 1;
    *width = (int)lround(display.frame.size.width * scale);
    *height = (int)lround(display.frame.size.height * scale);
}

/// Shows one display. Returns when another one is wanted, the displays changed, or the capture stopped (the reason).
static NSError *ShowDisplay(SCDisplay *display, NSInteger index) {
    View v = { 0 };
    PixelSize(display, &v.width, &v.height);
    SCStreamConfiguration *config = [SCStreamConfiguration new];
    config.width = (size_t)v.width;
    config.height = (size_t)v.height;
    config.pixelFormat = kCVPixelFormatType_32BGRA;
    config.colorSpaceName = kCGColorSpaceSRGB;
    config.minimumFrameInterval = CMTimeMake(1, 30);
    config.queueDepth = 6;
    config.showsCursor = NO;   // the console draws the pointer, so it moves without waiting for a picture
    config.captureResolution = SCCaptureResolutionBest;
    DHStream *source = [DHStream new];
    SCContentFilter *filter = [[SCContentFilter alloc] initWithDisplay:display excludingWindows:@[]];
    source.stream = [[SCStream alloc] initWithFilter:filter configuration:config delegate:source];
    __block NSError *problem = nil;
    NSError *added = nil;
    if (![source.stream addStreamOutput:source type:SCStreamOutputTypeScreen sampleHandlerQueue:dispatch_queue_create("screen", DISPATCH_QUEUE_SERIAL) error:&added]) return added;
    dispatch_semaphore_t started = dispatch_semaphore_create(0);
    [source.stream startCaptureWithCompletionHandler:^(NSError *error) { problem = error; dispatch_semaphore_signal(started); }];
    if (dispatch_semaphore_wait(started, dispatch_time(DISPATCH_TIME_NOW, 60 * NSEC_PER_SEC)) != 0)
        return [NSError errorWithDomain:DH_NAME code:1 userInfo:@{ NSLocalizedDescriptionKey: @"macOS didn't start showing the screen" }];
    if (problem) return problem;

    v.tilesX = (v.width + Tile - 1) / Tile;
    v.tilesY = (v.height + Tile - 1) / Tile;
    size_t tiles = (size_t)(v.tilesX * v.tilesY);
    v.previous = calloc((size_t)v.width * (size_t)v.height, 4);
    v.changed = calloc(tiles, sizeof(BOOL));
    v.blurry = calloc(tiles, sizeof(BOOL));
    v.changedAt = calloc(tiles, sizeof(int64_t));
    pthread_mutex_lock(&s_viewLock);
    s_viewFrame = display.frame;
    s_viewWidth = v.width;
    s_viewHeight = v.height;
    pthread_mutex_unlock(&s_viewLock);

    CVPixelBufferRef picture = NULL;
    DHVideo *video = nil;
    static BOOL videoBroken;
    BOOL everything = YES;
    int idle = 0;
    while (!source.stopped && !atomic_load(&s_reload) && atomic_load(&s_wantMonitor) == index) {
        @autoreleasepool {
            int caps = atomic_load(&s_caps);
            if (caps < 2) { usleep(20000); continue; }   // the console hasn't said what it can draw yet
            if (atomic_exchange(&s_resync, NO)) { everything = YES; video.forceKey = YES; }
            if (caps >= 3 && !videoBroken) { if (!video) video = [[DHVideo alloc] initForWidth:v.width height:v.height]; }
            else video = nil;
            if (video && atomic_load(&s_creditCount) == 0) video.waits++;   // the console is behind
            [video adjustBitrate];
            if (!TakeCredit()) continue;
            int64_t start = NowMs();
            CVPixelBufferRef newest = [source takeWithin:picture ? 0 : 500];
            if (newest) { if (picture) CVPixelBufferRelease(picture); picture = newest; }
            BOOL fits = picture && CVPixelBufferGetWidth(picture) >= (size_t)v.width && CVPixelBufferGetHeight(picture) >= (size_t)v.height;
            BOOL sent = fits && SendChanges(picture, newest != NULL, everything, &v, &video, &videoBroken);
            if (fits) everything = NO;
            if (!sent) ReturnCredit();
            BOOL moved = SendCursor();
            idle = sent || moved ? 0 : idle + 1;
            // Up to 30 a second while things change; slower when nothing has for a few seconds.
            int64_t pace = (idle > 90 ? 100 : FrameMs) - (NowMs() - start);
            if (pace > 0) usleep((useconds_t)pace * 1000);
        }
    }
    if (!source.stopped) [source stop];
    if (picture) CVPixelBufferRelease(picture);
    free(v.previous); free(v.changed); free(v.blurry); free(v.changedAt);
    return source.stopped;
}

static void Run(void) {
    BOOL greeted = NO;
    int failures = 0;
    for (;;) {
        @autoreleasepool {
            atomic_store(&s_reload, NO);
            atomic_store(&s_displays, DisplaysNow());
            NSError *error = nil;
            NSArray<SCDisplay *> *displays = Displays(&error);
            if (displays.count == 0) {
                if (++failures < 5) { sleep(1); continue; }
                DHSendJson(@{ @"t": @"failed", @"s": error ? @"macOS didn't let DeviceHaven see the screen." : @"This Mac has no display switched on." });
                DHFinish();
                return;
            }
            NSInteger primary = 0, index = atomic_load(&s_wantMonitor);
            NSMutableArray *list = [NSMutableArray array];
            for (NSUInteger i = 0; i < displays.count; i++) {
                int w, h;
                PixelSize(displays[i], &w, &h);
                BOOL main = displays[i].displayID == CGMainDisplayID();
                if (main) primary = (NSInteger)i;
                [list addObject:@{ @"w": @(w), @"h": @(h), @"primary": @(main) }];
            }
            if (index < 0 || index >= (NSInteger)displays.count) { index = primary; atomic_store(&s_wantMonitor, index); }
            NSDictionary *size = list[(NSUInteger)index];
            NSMutableDictionary *hello = [@{ @"t": greeted ? @"size" : @"hello", @"w": size[@"w"], @"h": size[@"h"], @"m": @(index), @"monitors": list } mutableCopy];
            if (!greeted) [hello addEntriesFromDictionary:@{ @"viewOnly": @(s_viewOnly), @"all": @NO }];
            DHSendJson(hello);
            greeted = YES;
            int64_t start = NowMs();
            error = ShowDisplay(displays[(NSUInteger)index], index);
            if (NowMs() - start > 10000) failures = 0;
            if (!error) continue;
            NSLog(@"Capture stopped: %@", error);
            // Stopped from the menu bar: that's a no, as clear as our own Stop button.
            if (error.code == SCStreamErrorUserStopped || error.code == SCStreamErrorUserDeclined || ++failures >= 5) {
                DHSendJson(@{ @"t": @"failed", @"s": error.code == SCStreamErrorUserStopped ? @"The person at the Mac stopped it." : @"macOS stopped showing the screen." });
                DHFinish();
                return;
            }
            sleep(1);
        }
    }
}

void DHCaptureStart(BOOL viewOnly) {
    s_viewOnly = viewOnly;
    s_credits = dispatch_semaphore_create(0);
    for (int i = 0; i < InFlight; i++) ReturnCredit();
    atomic_store(&s_wantMonitor, -1);
    NSThread *thread = [[NSThread alloc] initWithBlock:^{ Run(); }];
    thread.stackSize = 4 * 1024 * 1024;
    thread.qualityOfService = NSQualityOfServiceUserInitiated;
    [thread start];
}
