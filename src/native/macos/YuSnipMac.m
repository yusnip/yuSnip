// YuSnipMac.m — thin Objective-C bridge between yuSnip (.NET/Avalonia) and macOS native APIs.
//
// Compile (arm64):
//   clang -O2 -fPIC -shared -fobjc-arc -std=gnu11 \
//     -framework AppKit -framework CoreGraphics -framework Carbon \
//     -framework ScreenCaptureKit -framework ApplicationServices \
//     -o libYuSnipMac.dylib YuSnipMac.m
//
// All exported functions use plain C ABI so C# P/Invoke can call them directly.
// Screen buffers are BGRA (32bpp, 4 bytes/pixel, top-down, premultiplied), owned by the caller
// after ysm_capture_screen returns; free with ysm_free_buffer.

#import <AppKit/AppKit.h>
#import <objc/runtime.h>
#import <objc/message.h>
#import <CoreGraphics/CoreGraphics.h>
#import <Carbon/Carbon.h>
#import <ApplicationServices/ApplicationServices.h>
#import <ScreenCaptureKit/ScreenCaptureKit.h>
#import <AVFoundation/AVFoundation.h>
#import <CoreMedia/CoreMedia.h>
#import <CoreAudio/CoreAudioTypes.h>
#import <dlfcn.h>
#import <stdlib.h>
#import <string.h>
#import <pthread.h>
#include <errno.h>
#include <limits.h>
#include <math.h>
#include <time.h>
#include <sys/stat.h>
#include <fcntl.h>
#include <unistd.h>
#include <poll.h>
#include <signal.h>

#pragma mark - Geometry

typedef struct YsmRect { int32_t x; int32_t y; int32_t w; int32_t h; } YsmRect;
typedef struct YsmDisplay { YsmRect frame; YsmRect work; double scale; int32_t primary; char name[128]; } YsmDisplay;

// Capture/long-scroll overlays must cover the menu bar (24) and Dock (20). NSStatusWindowLevel
// is 25 and screen-saver level is 1000; Dock's main menu / notches can still float above, so we
// use 2000 — above everything the system draws. Native popup windows (ToolTip/ContextMenu at
// level 101) are lifted to 2001 above it via the native overlay popup guard in YuSnipMac.m.
static const NSInteger kYsmOverlayLevel = 2000;
static const NSInteger kYsmRaisedPopupLevel = 2001;

@interface NSWindow (YsmOverlayActivation)
- (void)_setPreventsActivation:(BOOL)flag;
- (void)_setAvoidsActivation:(BOOL)flag;
@end

// AppKit uses bottom-left origin; yuSnip uses top-left origin (Windows virtual screen style).
static CGFloat YsmVirtualHeight(void)
{
    CGFloat h = 0;
    for (NSScreen *s in [NSScreen screens]) h = MAX(h, NSMaxY(s.frame));
    return h;
}static NSRect YsmFlip(NSRect r)
{
    CGFloat h = YsmVirtualHeight();
    if (h <= 0) h = r.size.height;
    return NSMakeRect(r.origin.x, h - NSMaxY(r), r.size.width, r.size.height);
}

static NSWindow *YsmGetNSWindow(void *handle);

int32_t ysm_get_display_count(void)
{
    @autoreleasepool { return (int32_t)[[NSScreen screens] count]; }
}

int32_t ysm_get_displays(YsmDisplay *out, int32_t capacity)
{
    @autoreleasepool {
        NSArray<NSScreen *> *screens = [NSScreen screens];
        int32_t n = 0;
        for (NSScreen *s in screens) {
            if (n >= capacity) break;
            NSRect frame = YsmFlip(s.frame);
            NSRect work = YsmFlip(s.visibleFrame);
            out[n].frame = (YsmRect){ (int32_t)frame.origin.x, (int32_t)frame.origin.y,
                                      (int32_t)frame.size.width, (int32_t)frame.size.height };
            out[n].work = (YsmRect){ (int32_t)work.origin.x, (int32_t)work.origin.y,
                                     (int32_t)work.size.width, (int32_t)work.size.height };
            out[n].scale = s.backingScaleFactor;
            out[n].primary = (s == screens.firstObject) ? 1 : 0;
            NSString *name = s.localizedName ?: @"";
            strncpy(out[n].name, name.UTF8String, sizeof(out[n].name) - 1);
            out[n].name[sizeof(out[n].name) - 1] = '\0';
            n++;
        }
        return n;
    }
}

YsmRect ysm_get_virtual_screen(void)
{
    @autoreleasepool {
        NSArray<NSScreen *> *screens = [NSScreen screens];
        if (screens.count == 0) return (YsmRect){0, 0, 0, 0};
        CGFloat minX = CGFLOAT_MAX, minY = CGFLOAT_MAX, maxX = -CGFLOAT_MAX, maxY = -CGFLOAT_MAX;
        for (NSScreen *s in screens) {
            NSRect r = YsmFlip(s.frame);
            minX = MIN(minX, r.origin.x); minY = MIN(minY, r.origin.y);
            maxX = MAX(maxX, NSMaxX(r)); maxY = MAX(maxY, NSMaxY(r));
        }
        // yuSnip coordinate system is global virtual screen points (top-left origin);
        // SCScreenshotManager maps display.frame points directly to backing pixels.
        return (YsmRect){ (int32_t)minX, (int32_t)minY, (int32_t)(maxX - minX), (int32_t)(maxY - minY) };
    }
}

YsmRect ysm_get_cursor_position(void)
{
    @autoreleasepool {
        CGEventRef ev = CGEventCreate(NULL);
        CGPoint p = CGEventGetLocation(ev);
        if (ev) CFRelease(ev);
        // CGEvent location already uses global display points with top-left origin.
        return (YsmRect){ (int32_t)llround(p.x), (int32_t)llround(p.y), 0, 0 };
    }
}

#pragma mark - Screen capture (CG fast path + ScreenCaptureKit fallback)

// CGDisplayCreateImage is obsoleted in the macOS 15 SDK headers (still present and functional
// at runtime, and is the only fast synchronous path on macOS 11–13 where ScreenCaptureKit's
// SCScreenshotManager does not exist). Resolve it dynamically so the dylib builds against the
// modern SDK while still supporting macOS 11.
typedef CGImageRef (*YsmDisplayCreateImageFn)(CGDirectDisplayID);
static YsmDisplayCreateImageFn YsmDisplayCreateImage(void)
{
    static YsmDisplayCreateImageFn fn = NULL;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        fn = (YsmDisplayCreateImageFn)dlsym(RTLD_DEFAULT, "CGDisplayCreateImage");
    });
    return fn;
}

// Compute virtual screen rectangle in physical backing pixels (top-left origin).
static void YsmVirtualScreenPixels(int32_t *outMinX, int32_t *outMinY, int32_t *outW, int32_t *outH)
{
    NSArray<NSScreen *> *screens = [NSScreen screens];
    CGFloat globalMaxY = 0;
    for (NSScreen *s in screens) globalMaxY = MAX(globalMaxY, NSMaxY(s.frame));
    int32_t minX = INT32_MAX, minY = INT32_MAX, maxX = INT32_MIN, maxY = INT32_MIN;
    for (NSScreen *s in screens) {
        CGFloat scale = s.backingScaleFactor > 0 ? s.backingScaleFactor : 1.0;
        int32_t left = (int32_t)llround(s.frame.origin.x * scale);
        int32_t top = (int32_t)llround((globalMaxY - NSMaxY(s.frame)) * scale);
        int32_t w = (int32_t)llround(s.frame.size.width * scale);
        int32_t h = (int32_t)llround(s.frame.size.height * scale);
        if (left < minX) minX = left;
        if (top < minY) minY = top;
        if (left + w > maxX) maxX = left + w;
        if (top + h > maxY) maxY = top + h;
    }
    if (outMinX) *outMinX = minX;
    if (outMinY) *outMinY = minY;
    if (outW) *outW = (maxX == INT32_MIN) ? 0 : maxX - minX;
    if (outH) *outH = (maxY == INT32_MIN) ? 0 : maxY - minY;
}

// True when the CGImage's raw data provider is already 32bpp BGRA/X (little-endian, alpha
// first) — the exact layout of our capture buffer — so we can memcpy rows instead of
// CGContextDrawImage (which costs ~60ms for 5K frames vs ~1.5ms memcpy).
static BOOL YsmCGImageIsBGRA(CGImageRef img)
{
    if (!img) return NO;
    if (CGImageGetBitsPerComponent(img) != 8 || CGImageGetBitsPerPixel(img) != 32) return NO;
    CGBitmapInfo info = CGImageGetBitmapInfo(img);
    CGImageAlphaInfo alpha = (CGImageAlphaInfo)(info & kCGBitmapAlphaInfoMask);
    CGBitmapInfo order = info & kCGBitmapByteOrderMask;
    if (order != kCGBitmapByteOrder32Little) return NO;
    return alpha == kCGImageAlphaPremultipliedFirst || alpha == kCGImageAlphaNoneSkipFirst;
}

// Copy the (srcX,srcY)-offset crop of a BGRA CGImage into dst (top-left origin, dstStride bytes).
// Areas outside the source are filled opaque black.
static void YsmCopyBGRACrop(const uint8_t *src, int32_t srcWidth, int32_t srcHeight, int32_t srcBpr,
                            int32_t srcX, int32_t srcY,
                            uint8_t *dst, int32_t dstStride, int32_t dstW, int32_t dstH)
{
    uint32_t black = 0xFF000000u;
    int32_t copyW = MIN(dstW, srcWidth - MAX(0, srcX));
    if (srcX < 0) copyW = MIN(dstW + srcX, srcWidth);
    int32_t copyH = MIN(dstH, srcHeight - MAX(0, srcY));
    if (srcY < 0) copyH = MIN(dstH + srcY, srcHeight);
    int32_t dstStartX = srcX < 0 ? -srcX : 0;
    int32_t dstStartY = srcY < 0 ? -srcY : 0;
    for (int32_t y = 0; y < dstH; y++) {
        uint8_t *drow = dst + (size_t)y * dstStride;
        int32_t sy = srcY + y;
        if (sy < 0 || sy >= srcHeight || copyW <= 0) {
            uint32_t *p = (uint32_t *)drow;
            for (int32_t x = 0; x < dstW; x++) p[x] = black;
            continue;
        }
        if (dstStartX > 0) {
            uint32_t *p = (uint32_t *)drow;
            for (int32_t x = 0; x < dstStartX && x < dstW; x++) p[x] = black;
        }
        int32_t sx = srcX < 0 ? 0 : srcX;
        if (copyW > 0 && dstStartX < dstW)
            memcpy(drow + (size_t)dstStartX * 4, src + (size_t)sy * srcBpr + (size_t)sx * 4, (size_t)MIN(copyW, dstW - dstStartX) * 4);
        int32_t filled = dstStartX + MAX(0, copyW);
        if (filled < dstW) {
            uint32_t *p = (uint32_t *)(drow + (size_t)filled * 4);
            for (int32_t x = filled; x < dstW; x++) p[x - filled] = black;
        }
    }
    (void)copyH; (void)dstStartY; (void)srcWidth; (void)srcHeight; (void)srcBpr; (void)srcX; (void)srcY;
}

// Fast synchronous full-screen capture using CGDisplayCreateImage (≈20–45ms for 5K Retina,
// vs ≈170ms for SCScreenshotManager). Copies directly into the caller's BGRA buffer.
static int32_t YsmCaptureScreenCGInto(uint8_t *dst, int32_t dstStride,
                                      int32_t vw, int32_t vh, int32_t minX, int32_t minY,
                                      char *errBuf, int32_t errLen)
{
    YsmDisplayCreateImageFn createImage = YsmDisplayCreateImage();
    if (!createImage) return 0;
    NSArray<NSScreen *> *screens = [NSScreen screens];
    if (screens.count == 0) return 0;
    CGFloat globalMaxY = 0;
    for (NSScreen *s in screens) globalMaxY = MAX(globalMaxY, NSMaxY(s.frame));
    int64_t area = 0;
    for (NSScreen *s in screens) {
        CGFloat scale = s.backingScaleFactor > 0 ? s.backingScaleFactor : 1.0;
        area += (int64_t)llround(s.frame.size.width * scale) * (int64_t)llround(s.frame.size.height * scale);
    }
    // Fetch every display image first and verify they're in our direct-copy format.
    NSMutableArray *images = [NSMutableArray array];
    BOOL allDirect = YES;
    for (NSScreen *s in screens) {
        CGDirectDisplayID did = [s.deviceDescription[@"NSScreenNumber"] unsignedIntValue];
        CGImageRef img = createImage(did);
        if (!img) { allDirect = NO; break; }
        if (!YsmCGImageIsBGRA(img)) allDirect = NO;
        [images addObject:(__bridge id)img];
        CGImageRelease(img);
    }
    if (images.count == 0) {
        if (errBuf && errLen > 0) strncpy(errBuf, "CGDisplayCreateImage failed", errLen - 1);
        return 0;
    }
    if (allDirect) {
        if (area < (int64_t)vw * vh) {
            uint32_t black = 0xFF000000u, *p = (uint32_t *)dst;
            for (int64_t i = 0; i < (int64_t)vw * vh; i++) p[i] = black;
        }
        NSUInteger idx = 0;
        for (NSScreen *s in screens) {
            if (idx >= images.count) break;
            CGImageRef img = (__bridge CGImageRef)images[idx++];
            size_t iw = CGImageGetWidth(img), ih = CGImageGetHeight(img);
            CFDataRef data = CGDataProviderCopyData(CGImageGetDataProvider(img));
            if (!data) continue;
            const uint8_t *src = CFDataGetBytePtr(data);
            size_t len = CFDataGetLength(data);
            int32_t bpr = (int32_t)(ih > 0 ? len / ih : 0);
            CGFloat scale = s.backingScaleFactor > 0 ? s.backingScaleFactor : 1.0;
            int32_t left = (int32_t)llround(s.frame.origin.x * scale) - minX;
            int32_t top = (int32_t)llround((globalMaxY - NSMaxY(s.frame)) * scale) - minY;
            if (left < 0 || top < 0 || (int32_t)iw <= 0 || (int32_t)ih <= 0 || bpr <= 0) { CFRelease(data); continue; }
            int32_t copyW = MIN((int32_t)iw, vw - left);
            int32_t copyH = MIN((int32_t)ih, vh - top);
            for (int32_t y = 0; y < copyH; y++) {
                memcpy(dst + (size_t)(top + y) * dstStride + (size_t)left * 4,
                       src + (size_t)y * bpr, (size_t)copyW * 4);
            }
            CFRelease(data);
        }
        return 1;
    }
    // Fallback: draw via CGBitmapContext (handles unusual pixel formats).
    CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
    if (!cs) return 0;
    CGContextRef ctx = CGBitmapContextCreate(dst, (size_t)vw, (size_t)vh, 8, (size_t)dstStride, cs,
                                             kCGBitmapByteOrder32Little | kCGImageAlphaPremultipliedFirst);
    CGColorSpaceRelease(cs);
    if (!ctx) return 0;
    CGContextSetInterpolationQuality(ctx, kCGInterpolationNone);
    CGContextSetBlendMode(ctx, kCGBlendModeCopy);
    if (area < (int64_t)vw * vh) {
        CGContextSetRGBFillColor(ctx, 0, 0, 0, 1);
        CGContextFillRect(ctx, CGRectMake(0, 0, (double)vw, (double)vh));
        CGContextSetBlendMode(ctx, kCGBlendModeCopy);
    }
    NSUInteger idx = 0;
    for (NSScreen *s in screens) {
        if (idx >= images.count) break;
        CGImageRef img = (__bridge CGImageRef)images[idx++];
        CGFloat scale = s.backingScaleFactor > 0 ? s.backingScaleFactor : 1.0;
        int32_t left = (int32_t)llround(s.frame.origin.x * scale) - minX;
        int32_t top = (int32_t)llround((globalMaxY - NSMaxY(s.frame)) * scale) - minY;
        int32_t w = (int32_t)llround(s.frame.size.width * scale);
        int32_t h = (int32_t)llround(s.frame.size.height * scale);
        CGRect rect = CGRectMake((double)left, (double)(vh - top - h), (double)w, (double)h);
        CGContextDrawImage(ctx, rect, img);
    }
    CGContextRelease(ctx);
    return 1;
}

// Single synchronous screen snapshot via ScreenCaptureKit, normalized to top-down BGRA.
// Captures at the display's backing-pixel resolution (points × backingScaleFactor) so Retina
// screenshots stay sharp; returns a newly malloc'd buffer owned by the caller.
static uint8_t *YsmCaptureOneDisplay(SCContentFilter *filter, int32_t wantW, int32_t wantH,
                                     int32_t *outW, int32_t *outH, char *errBuf, int32_t errLen)
{
    *outW = 0; *outH = 0;
    if (@available(macOS 14.0, *)) {
        dispatch_semaphore_t sem = dispatch_semaphore_create(0);
        __block CGImageRef result = NULL;
        __block NSError *lastErr = nil;
        SCStreamConfiguration *config = [[SCStreamConfiguration alloc] init];
        if (wantW > 0 && wantH > 0) {
            config.width = (size_t)wantW;
            config.height = (size_t)wantH;
        }
        config.captureResolution = SCCaptureResolutionBest;
        config.showsCursor = NO;
        [SCScreenshotManager captureImageWithFilter:filter configuration:config
                                  completionHandler:^(CGImageRef _Nullable image, NSError * _Nullable error) {
            if (image) result = CGImageRetain(image);
            else lastErr = error;
            dispatch_semaphore_signal(sem);
        }];
        dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 8 * NSEC_PER_SEC));
        if (!result) {
            if (errBuf && errLen > 0 && lastErr) {
                strncpy(errBuf, lastErr.localizedDescription.UTF8String, errLen - 1);
                errBuf[errLen - 1] = '\0';
            }
            return NULL;
        }
        size_t w = CGImageGetWidth(result);
        size_t h = CGImageGetHeight(result);
        size_t row = w * 4;
        uint8_t *dst = (uint8_t *)calloc(h, row);
        if (dst) {
            CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
            CGContextRef ctx = CGBitmapContextCreate(dst, w, h, 8, row, cs,
                kCGBitmapByteOrder32Little | kCGImageAlphaPremultipliedFirst);
            if (ctx) {
                CGContextDrawImage(ctx, CGRectMake(0, 0, w, h), result);
                CGContextRelease(ctx);
            } else { free(dst); dst = NULL; }
            CGColorSpaceRelease(cs);
        }
        CGImageRelease(result);
        if (dst) { *outW = (int32_t)w; *outH = (int32_t)h; }
        return dst;
    }
    if (errBuf && errLen > 0) strncpy(errBuf, "ScreenCaptureKit requires macOS 14+", errLen - 1);
    return NULL;
}

int32_t ysm_capture_screen_into(uint8_t *dst, int32_t dstStride, int32_t *outW, int32_t *outH,
                                 char *errBuf, int32_t errLen)
{
    @autoreleasepool {
        if (outW) *outW = 0;
        if (outH) *outH = 0;
        if (!CGPreflightScreenCaptureAccess()) {
            if (errBuf && errLen > 0) strncpy(errBuf, "Screen Recording permission denied", errLen - 1);
            return 0;
        }
        int32_t minX = 0, minY = 0, vw = 0, vh = 0;
        YsmVirtualScreenPixels(&minX, &minY, &vw, &vh);
        if (vw <= 0 || vh <= 0) {
            if (errBuf && errLen > 0) strncpy(errBuf, "No active displays", errLen - 1);
            return 0;
        }
        if (outW) *outW = vw;
        if (outH) *outH = vh;
        if (!dst || dstStride < vw * 4) {
            if (errBuf && errLen > 0) strncpy(errBuf, "Invalid capture buffer", errLen - 1);
            return 0;
        }

        // Fast path: CGDisplayCreateImage into caller buffer (~25ms vs ~170ms SCK).
        if (YsmCaptureScreenCGInto(dst, dstStride, vw, vh, minX, minY, errBuf, errLen)) return 1;

        // Fallback: ScreenCaptureKit SCScreenshotManager (macOS 14+).
        if (@available(macOS 14.0, *)) {
            NSArray<NSScreen *> *screens = [NSScreen screens];
            if (screens.count == 0) {
                if (errBuf && errLen > 0) strncpy(errBuf, "No active displays", errLen - 1);
                return 0;
            }
            dispatch_semaphore_t sem = dispatch_semaphore_create(0);
            __block SCShareableContent *content = nil;
            __block NSError *lastErr = nil;
            [SCShareableContent getShareableContentWithCompletionHandler:^(SCShareableContent * _Nullable c, NSError * _Nullable error) {
                content = c;
                lastErr = error;
                dispatch_semaphore_signal(sem);
            }];
            dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 8 * NSEC_PER_SEC));
            if (!content || content.displays.count == 0) {
                if (errBuf && errLen > 0 && lastErr) {
                    strncpy(errBuf, lastErr.localizedDescription.UTF8String, errLen - 1);
                    errBuf[errLen - 1] = '\0';
                }
                return 0;
            }
            CGFloat globalMaxY = 0;
            for (NSScreen *s in screens) globalMaxY = MAX(globalMaxY, NSMaxY(s.frame));
            int copied = 0;
            for (SCDisplay *display in content.displays) {
                NSScreen *screen = nil;
                CGDirectDisplayID did = display.displayID;
                for (NSScreen *s in screens) {
                    NSNumber *num = s.deviceDescription[@"NSScreenNumber"];
                    if (num && (CGDirectDisplayID)num.unsignedIntValue == did) { screen = s; break; }
                }
                if (!screen) {
                    for (NSScreen *s in screens) {
                        if (fabs(s.frame.size.width - display.frame.size.width) < 1.5 &&
                            fabs(s.frame.size.height - display.frame.size.height) < 1.5) { screen = s; break; }
                    }
                }
                if (!screen) screen = screens.firstObject;
                CGFloat scale = screen.backingScaleFactor > 0 ? screen.backingScaleFactor : 1.0;
                CGRect dRect = screen.frame;
                int32_t wantW = (int32_t)llround(dRect.size.width * scale);
                int32_t wantH = (int32_t)llround(dRect.size.height * scale);
                SCContentFilter *filter = [[SCContentFilter alloc] initWithDisplay:display excludingWindows:@[]];
                if (!filter) continue;
                int32_t dw = 0, dh = 0;
                uint8_t *bgra = YsmCaptureOneDisplay(filter, wantW, wantH, &dw, &dh, errBuf, errLen);
                if (!bgra) continue;
                int32_t left = (int32_t)llround(dRect.origin.x * scale) - minX;
                int32_t top = (int32_t)llround((globalMaxY - NSMaxY(dRect)) * scale) - minY;
                for (int32_t y = 0; y < dh && top + y >= 0 && top + y < vh; y++) {
                    int32_t copyW = dw;
                    if (left < 0) copyW += left;
                    if (left + copyW > vw) copyW = vw - left;
                    if (copyW <= 0) continue;
                    int32_t srcX = left < 0 ? -left : 0;
                    memcpy(dst + (size_t)(top + y) * dstStride + (size_t)(left + srcX) * 4,
                           bgra + (size_t)y * dw * 4 + (size_t)srcX * 4, (size_t)copyW * 4);
                }
                free(bgra);
                copied++;
            }
            if (copied == 0) {
                if (errBuf && errLen > 0) strncpy(errBuf, "ScreenCaptureKit returned no images", errLen - 1);
                return 0;
            }
            return 1;
        }
        if (errBuf && errLen > 0) strncpy(errBuf, "Screen capture unavailable", errLen - 1);
        return 0;
    }
}

uint8_t *ysm_capture_screen(int32_t *outW, int32_t *outH, int32_t *outStride, char *errBuf, int32_t errLen)
{
    @autoreleasepool {
        *outW = 0; *outH = 0; *outStride = 0;
        int32_t minX = 0, minY = 0, vw = 0, vh = 0;
        YsmVirtualScreenPixels(&minX, &minY, &vw, &vh);
        if (vw <= 0 || vh <= 0) {
            if (errBuf && errLen > 0) strncpy(errBuf, "No active displays", errLen - 1);
            return NULL;
        }
        int32_t stride = vw * 4;
        uint8_t *dst = (uint8_t *)calloc((size_t)stride * vh, 1);
        if (!dst) return NULL;
        int32_t w = 0, h = 0;
        if (!ysm_capture_screen_into(dst, stride, &w, &h, errBuf, errLen)) {
            free(dst);
            return NULL;
        }
        *outW = w; *outH = h; *outStride = stride;
        return dst;
    }
}

// Cached shareable content: SCShareableContent discovery is comparatively slow and the long-scroll
// capture loop calls region capture at frame rate. Refresh on failure or after a short TTL.
static SCShareableContent *g_shareableContent = nil;
static CFAbsoluteTime g_shareableContentAt = 0;

static SCShareableContent *YsmGetShareableContent(char *errBuf, int32_t errLen)
{
    if (@available(macOS 14.0, *)) {
        CFAbsoluteTime now = CFAbsoluteTimeGetCurrent();
        if (g_shareableContent && now - g_shareableContentAt < 5.0) return g_shareableContent;
        dispatch_semaphore_t sem = dispatch_semaphore_create(0);
        __block SCShareableContent *content = nil;
        __block NSError *lastErr = nil;
        [SCShareableContent getShareableContentWithCompletionHandler:^(SCShareableContent * _Nullable c, NSError * _Nullable error) {
            content = c;
            lastErr = error;
            dispatch_semaphore_signal(sem);
        }];
        dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 8 * NSEC_PER_SEC));
        if (content && content.displays.count > 0) {
            g_shareableContent = content;
            g_shareableContentAt = now;
            return content;
        }
        if (errBuf && errLen > 0 && lastErr) {
            strncpy(errBuf, lastErr.localizedDescription.UTF8String, errLen - 1);
            errBuf[errLen - 1] = '\0';
        }
    }
    return nil;
}

// Capture one physical-pixel rectangle into a caller-provided BGRA top-down buffer.
// x/y/w/h are top-left virtual-screen physical pixels, dstStride is in bytes.
int32_t ysm_capture_region_into(int32_t x, int32_t y, int32_t w, int32_t h, int32_t includeCursor,
                                 uint8_t *dst, int32_t dstStride, char *errBuf, int32_t errLen)
{
    @autoreleasepool {
        if (!dst || w <= 0 || h <= 0 || dstStride < w * 4) {
            if (errBuf && errLen > 0) strncpy(errBuf, "Invalid capture region or buffer", errLen - 1);
            return 0;
        }
        if (!CGPreflightScreenCaptureAccess()) {
            if (errBuf && errLen > 0) strncpy(errBuf, "Screen Recording permission denied", errLen - 1);
            return 0;
        }
        // Fast path: CGDisplayCreateImage + crop (macOS 11+).
        {
            YsmDisplayCreateImageFn createImage = YsmDisplayCreateImage();
            NSArray<NSScreen *> *screens = [NSScreen screens];
            if (createImage && screens.count > 0) {
                CGFloat globalMaxY = 0;
                for (NSScreen *s in screens) globalMaxY = MAX(globalMaxY, NSMaxY(s.frame));
                int32_t cx = x + w / 2, cy = y + h / 2;
                NSScreen *screen = nil;
                for (NSScreen *s in screens) {
                    CGFloat sc = s.backingScaleFactor > 0 ? s.backingScaleFactor : 1.0;
                    CGRect f = s.frame;
                    int32_t left = (int32_t)llround(f.origin.x * sc);
                    int32_t top = (int32_t)llround((globalMaxY - NSMaxY(f)) * sc);
                    int32_t rw = (int32_t)llround(f.size.width * sc);
                    int32_t rh = (int32_t)llround(f.size.height * sc);
                    if (cx >= left && cx < left + rw && cy >= top && cy < top + rh) { screen = s; break; }
                }
                if (screen) {
                    CGFloat scale = screen.backingScaleFactor > 0 ? screen.backingScaleFactor : 1.0;
                    CGRect frame = screen.frame;
                    int32_t leftPx = (int32_t)llround(frame.origin.x * scale);
                    int32_t topPx = (int32_t)llround((globalMaxY - NSMaxY(frame)) * scale);
                    int32_t sx = x - leftPx, sy = y - topPx;
                    CGDirectDisplayID did = [screen.deviceDescription[@"NSScreenNumber"] unsignedIntValue];
                    CGImageRef img = createImage(did);
                    if (img) {
                        int32_t iw = (int32_t)CGImageGetWidth(img), ih = (int32_t)CGImageGetHeight(img);
                        if (YsmCGImageIsBGRA(img)) {
                            CFDataRef data = CGDataProviderCopyData(CGImageGetDataProvider(img));
                            if (data) {
                                const uint8_t *src = CFDataGetBytePtr(data);
                                int32_t bpr = ih > 0 ? (int32_t)(CFDataGetLength(data) / ih) : 0;
                                if (src && bpr > 0) {
                                    YsmCopyBGRACrop(src, iw, ih, bpr, sx, sy, dst, dstStride, w, h);
                                    CFRelease(data);
                                    CGImageRelease(img);
                                    return 1;
                                }
                                CFRelease(data);
                            }
                        }
                        CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
                        CGContextRef ctx = CGBitmapContextCreate(dst, (size_t)w, (size_t)h, 8, (size_t)dstStride, cs,
                            kCGBitmapByteOrder32Little | kCGImageAlphaPremultipliedFirst);
                        CGColorSpaceRelease(cs);
                        if (ctx) {
                            if (x < leftPx || y < topPx || x + w > leftPx + iw || y + h > topPx + ih) {
                                CGContextSetRGBFillColor(ctx, 0, 0, 0, 1);
                                CGContextFillRect(ctx, CGRectMake(0, 0, w, h));
                            }
                            CGContextSetInterpolationQuality(ctx, kCGInterpolationNone);
                            CGContextSetBlendMode(ctx, kCGBlendModeCopy);
                            CGContextDrawImage(ctx, CGRectMake((double)(-sx), (double)(h + sy - ih),
                                                               (double)iw, (double)ih), img);
                            CGContextRelease(ctx);
                            CGImageRelease(img);
                            return 1;
                        }
                        CGImageRelease(img);
                    }
                }
            }
        }
        if (@available(macOS 14.0, *)) {
            SCShareableContent *content = YsmGetShareableContent(errBuf, errLen);
            if (!content) return 0;
            NSArray<NSScreen *> *screens = [NSScreen screens];
            if (screens.count == 0) {
                if (errBuf && errLen > 0) strncpy(errBuf, "No active displays", errLen - 1);
                return 0;
            }
            CGFloat globalMaxY = 0;
            for (NSScreen *s in screens) globalMaxY = MAX(globalMaxY, NSMaxY(s.frame));
            int32_t cx = x + w / 2, cy = y + h / 2;
            NSScreen *screen = nil;
            for (NSScreen *s in screens) {
                CGFloat sc = s.backingScaleFactor > 0 ? s.backingScaleFactor : 1.0;
                CGRect f = s.frame;
                int32_t left = (int32_t)llround(f.origin.x * sc);
                int32_t top = (int32_t)llround((globalMaxY - NSMaxY(f)) * sc);
                int32_t rw = (int32_t)llround(f.size.width * sc);
                int32_t rh = (int32_t)llround(f.size.height * sc);
                if (cx >= left && cx < left + rw && cy >= top && cy < top + rh) { screen = s; break; }
            }
            if (!screen) screen = screens.firstObject;
            CGFloat scale = screen.backingScaleFactor > 0 ? screen.backingScaleFactor : 1.0;
            CGRect frame = screen.frame;
            int32_t leftPx = (int32_t)llround(frame.origin.x * scale);
            int32_t topPx = (int32_t)llround((globalMaxY - NSMaxY(frame)) * scale);
            // Clamp the request to this display so sourceRect stays valid.
            int32_t rx = MAX(x, leftPx), ry = MAX(y, topPx);
            int32_t rRight = MIN(x + w, leftPx + (int32_t)llround(frame.size.width * scale));
            int32_t rBottom = MIN(y + h, topPx + (int32_t)llround(frame.size.height * scale));
            int32_t rw = rRight - rx, rh = rBottom - ry;
            if (rw <= 0 || rh <= 0) {
                if (errBuf && errLen > 0) strncpy(errBuf, "Capture region outside display", errLen - 1);
                return 0;
            }
            SCDisplay *target = nil;
            CGDirectDisplayID did = [screen.deviceDescription[@"NSScreenNumber"] unsignedIntValue];
            for (SCDisplay *d in content.displays) {
                if (d.displayID == did) { target = d; break; }
            }
            if (!target) {
                for (SCDisplay *d in content.displays) {
                    if (fabs(d.frame.size.width - frame.size.width) < 1.5 &&
                        fabs(d.frame.size.height - frame.size.height) < 1.5) { target = d; break; }
                }
            }
            if (!target) target = content.displays.firstObject;
            SCContentFilter *filter = [[SCContentFilter alloc] initWithDisplay:target excludingWindows:@[]];
            if (!filter) return 0;

            dispatch_semaphore_t sem = dispatch_semaphore_create(0);
            __block CGImageRef result = NULL;
            __block NSError *lastErr = nil;
            SCStreamConfiguration *config = [[SCStreamConfiguration alloc] init];
            config.width = (size_t)w;
            config.height = (size_t)h;
            config.captureResolution = SCCaptureResolutionBest;
            config.showsCursor = includeCursor ? YES : NO;
            // sourceRect is in display-local points with top-left origin.
            config.sourceRect = CGRectMake((double)(rx - leftPx) / scale, (double)(ry - topPx) / scale,
                                           (double)w / scale, (double)h / scale);
            [SCScreenshotManager captureImageWithFilter:filter configuration:config
                                      completionHandler:^(CGImageRef _Nullable image, NSError * _Nullable error) {
                if (image) result = CGImageRetain(image);
                else lastErr = error;
                dispatch_semaphore_signal(sem);
            }];
            dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 8 * NSEC_PER_SEC));
            if (!result) {
                g_shareableContent = nil;
                if (errBuf && errLen > 0 && lastErr) {
                    strncpy(errBuf, lastErr.localizedDescription.UTF8String, errLen - 1);
                    errBuf[errLen - 1] = '\0';
                }
                return 0;
            }
            size_t iw = CGImageGetWidth(result), ih = CGImageGetHeight(result);
            CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
            CGContextRef ctx = CGBitmapContextCreate(dst, iw, ih, 8, dstStride, cs,
                kCGBitmapByteOrder32Little | kCGImageAlphaPremultipliedFirst);
            if (ctx) {
                CGContextSetInterpolationQuality(ctx, kCGInterpolationNone);
                CGContextDrawImage(ctx, CGRectMake(0, 0, iw, ih), result);
                CGContextRelease(ctx);
            }
            CGColorSpaceRelease(cs);
            CGImageRelease(result);
            return ctx != NULL ? 1 : 0;
        }
        if (errBuf && errLen > 0) strncpy(errBuf, "ScreenCaptureKit requires macOS 14+", errLen - 1);
        return 0;
    }
}

// Live ScreenCaptureKit stream for the long-scroll capture loop: a single SCStream feeds a
// lock-protected ring of complete BGRA region frames. Every delivered frame is kept in capture
// order until the managed reader consumes it, so consecutive scroll positions are never lost to
// polling latency (a "latest frame only" buffer made the stitcher see 200-500px jumps whenever
// it fell behind, which is what produced torn/repeated bands in the output).
//
// ScreenCaptureKit only delivers a frame when the captured display changes, so an idle screen
// simply means "no frame"; the reader blocks on a condition variable instead of busy-polling.
@interface YsmRegionStream : NSObject <SCStreamOutput, SCStreamDelegate>
@property (nonatomic, strong) SCStream *stream;
@property (nonatomic, strong) dispatch_queue_t queue;
@property (nonatomic, readonly) int32_t width;
@property (nonatomic, readonly) int32_t height;
@property (nonatomic, readonly) int32_t slotCount;
@property (nonatomic, readonly) uint64_t writtenFrames;
@property (nonatomic, readonly) uint64_t readFrames;
@property (nonatomic, readonly) uint64_t droppedFrames;
@property (nonatomic, readonly) uint64_t latestFrameId;
@property (nonatomic, readonly) BOOL stopped;
@end

@implementation YsmRegionStream {
    pthread_mutex_t _lock;
    pthread_cond_t _readable;
    uint8_t *_ring;          // _slotCount slots, each _frameBytes
    uint64_t *_slotIds;      // frame id stored in each slot
    int32_t _slotCount;
    size_t _frameBytes;
    uint64_t _written, _read, _dropped, _frameId;
    BOOL _stopped;
    int32_t _sizeMismatchFrames;
}

- (instancetype)initWithWidth:(int32_t)w height:(int32_t)h slotCount:(int32_t)slots
{
    if ((self = [super init])) {
        _width = w; _height = h;
        _frameBytes = (size_t)w * (size_t)h * 4;
        _slotCount = (int32_t)MAX(2, slots);
        pthread_mutex_init(&_lock, NULL);
        pthread_cond_init(&_readable, NULL);
        _ring = (uint8_t *)calloc((size_t)_slotCount, _frameBytes);
        _slotIds = (uint64_t *)calloc((size_t)_slotCount, sizeof(uint64_t));
        _queue = dispatch_queue_create("top.yusnip.region-stream", DISPATCH_QUEUE_SERIAL);
    }
    return self;
}

- (void)dealloc
{
    if (_ring) free(_ring);
    if (_slotIds) free(_slotIds);
    pthread_mutex_destroy(&_lock);
    pthread_cond_destroy(&_readable);
}

- (BOOL)hasBuffer { return _ring != NULL && _slotIds != NULL; }

- (void)stream:(SCStream *)stream didOutputSampleBuffer:(CMSampleBufferRef)sampleBuffer ofType:(SCStreamOutputType)type
{
    if (type != SCStreamOutputTypeScreen || !sampleBuffer || !CMSampleBufferIsValid(sampleBuffer)) return;
    CVImageBufferRef image = CMSampleBufferGetImageBuffer(sampleBuffer);
    if (!image) return;
    CVPixelBufferLockBaseAddress(image, kCVPixelBufferLock_ReadOnly);
    size_t w = CVPixelBufferGetWidth(image);
    size_t h = CVPixelBufferGetHeight(image);
    size_t bpr = CVPixelBufferGetBytesPerRow(image);
    uint8_t *base = (uint8_t *)CVPixelBufferGetBaseAddress(image);
    if (base && w == (size_t)_width && h == (size_t)_height && _ring) {
        pthread_mutex_lock(&_lock);
        int32_t slot = (int32_t)(_written % (uint64_t)_slotCount);
        uint8_t *dst = _ring + (size_t)slot * _frameBytes;
        size_t rowBytes = (size_t)_width * 4;
        for (int32_t y = 0; y < _height; y++)
            memcpy(dst + (size_t)y * rowBytes, base + (size_t)y * bpr, rowBytes);
        _frameId++;
        _slotIds[slot] = _frameId;
        // The reader fell more than a whole ring behind: the oldest slot is being overwritten.
        if (_written - _read >= (uint64_t)_slotCount) { _read++; _dropped++; }
        _written++;
        pthread_cond_broadcast(&_readable);
        pthread_mutex_unlock(&_lock);
    } else if (base) {
        pthread_mutex_lock(&_lock);
        _sizeMismatchFrames++;
        pthread_mutex_unlock(&_lock);
    }
    CVPixelBufferUnlockBaseAddress(image, kCVPixelBufferLock_ReadOnly);
}

- (void)stream:(SCStream *)stream didStopWithError:(NSError *)error
{
    (void)stream; (void)error;
    pthread_mutex_lock(&_lock);
    _stopped = YES;
    pthread_cond_broadcast(&_readable);
    pthread_mutex_unlock(&_lock);
}

/// Blocks up to timeoutMs for the next unconsumed frame (capture order) and copies it out.
/// Returns 1 = frame copied, 0 = no frame within the timeout (idle screen), -1 = stream stopped/failed.
- (int32_t)readNextInto:(uint8_t *)dst stride:(int32_t)dstStride timeoutMs:(int32_t)timeoutMs outId:(uint64_t *)outId
{
    if (!dst) return -1;
    struct timespec deadline;
    clock_gettime(CLOCK_REALTIME, &deadline);
    deadline.tv_nsec += (long)(MAX(0, timeoutMs)) * 1000000L;
    while (deadline.tv_nsec >= 1000000000L) { deadline.tv_nsec -= 1000000000L; deadline.tv_sec++; }
    int32_t result = 0;
    pthread_mutex_lock(&_lock);
    while (_read >= _written) {
        if (_stopped) { result = -1; break; }
        int rc = pthread_cond_timedwait(&_readable, &_lock, &deadline);
        if (rc == ETIMEDOUT) { if (_read >= _written) { result = _stopped ? -1 : 0; break; } }
        else if (rc != 0) { result = -1; break; }
    }
    if (result == 0 && _read < _written) {
        int32_t slot = (int32_t)(_read % (uint64_t)_slotCount);
        const uint8_t *src = _ring + (size_t)slot * _frameBytes;
        int32_t rowBytes = _width * 4;
        if (dstStride == rowBytes) {
            memcpy(dst, src, _frameBytes);
        } else {
            int32_t copyBytes = MIN(rowBytes, dstStride);
            for (int32_t y = 0; y < _height; y++)
                memcpy(dst + (size_t)y * dstStride, src + (size_t)y * rowBytes, (size_t)copyBytes);
        }
        if (outId) *outId = _slotIds[slot];
        _read++;
        result = 1;
    }
    pthread_mutex_unlock(&_lock);
    return result;
}

- (void)getStats:(uint64_t *)written read:(uint64_t *)read dropped:(uint64_t *)dropped latest:(uint64_t *)latest mismatch:(uint64_t *)mismatch
{
    pthread_mutex_lock(&_lock);
    if (written) *written = _written;
    if (read) *read = _read;
    if (dropped) *dropped = _dropped;
    if (latest) *latest = _frameId;
    if (mismatch) *mismatch = (uint64_t)_sizeMismatchFrames;
    pthread_mutex_unlock(&_lock);
}
@end

static YsmRegionStream *gRegionStream = nil;

// Byte budget for the native frame ring. Enough for ~0.6 s of 30 fps frames at a 1080x780 region,
// so a slow stitch pass can catch up without losing intermediate scroll positions.
static const int64_t YsmRegionRingBudgetBytes = 64LL * 1024 * 1024;

int32_t ysm_region_stream_start(int32_t x, int32_t y, int32_t w, int32_t h, int32_t fps,
                                char *errBuf, int32_t errLen)
{
    @autoreleasepool {
        if (gRegionStream) { extern void ysm_region_stream_stop(void); ysm_region_stream_stop(); }
        if (!CGPreflightScreenCaptureAccess()) {
            if (errBuf && errLen > 0) strncpy(errBuf, "Screen Recording permission denied", errLen - 1);
            return 0;
        }
        if (@available(macOS 12.3, *)) {
            if (w <= 0 || h <= 0) return 0;
            dispatch_semaphore_t sem = dispatch_semaphore_create(0);
            __block SCShareableContent *content = nil;
            __block NSError *lastErr = nil;
            [SCShareableContent getShareableContentWithCompletionHandler:^(SCShareableContent * _Nullable c, NSError * _Nullable error) {
                content = c; lastErr = error; dispatch_semaphore_signal(sem);
            }];
            dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 8 * NSEC_PER_SEC));
            if (!content || content.displays.count == 0) {
                if (errBuf && errLen > 0 && lastErr) {
                    strncpy(errBuf, lastErr.localizedDescription.UTF8String, errLen - 1);
                    errBuf[errLen - 1] = '\0';
                }
                return 0;
            }
            // ShareableContent refreshed here so current-process windows (overlay/control/preview)
            // are excluded from the streamed frames.
            g_shareableContent = content;
            g_shareableContentAt = CFAbsoluteTimeGetCurrent();
            NSArray<NSScreen *> *screens = [NSScreen screens];
            if (screens.count == 0) return 0;
            CGFloat globalMaxY = 0;
            for (NSScreen *s in screens) globalMaxY = MAX(globalMaxY, NSMaxY(s.frame));
            int32_t cx = x + w / 2, cy = y + h / 2;
            NSScreen *screen = nil;
            for (NSScreen *s in screens) {
                CGFloat sc = s.backingScaleFactor > 0 ? s.backingScaleFactor : 1.0;
                CGRect f = s.frame;
                int32_t left = (int32_t)llround(f.origin.x * sc);
                int32_t top = (int32_t)llround((globalMaxY - NSMaxY(f)) * sc);
                int32_t rw = (int32_t)llround(f.size.width * sc);
                int32_t rh = (int32_t)llround(f.size.height * sc);
                if (cx >= left && cx < left + rw && cy >= top && cy < top + rh) { screen = s; break; }
            }
            if (!screen) screen = screens.firstObject;
            CGFloat scale = screen.backingScaleFactor > 0 ? screen.backingScaleFactor : 1.0;
            CGRect frame = screen.frame;
            int32_t leftPx = (int32_t)llround(frame.origin.x * scale);
            int32_t topPx = (int32_t)llround((globalMaxY - NSMaxY(frame)) * scale);
            CGDirectDisplayID did = [screen.deviceDescription[@"NSScreenNumber"] unsignedIntValue];
            SCDisplay *target = nil;
            for (SCDisplay *d in content.displays)
                if (d.displayID == did) { target = d; break; }
            if (!target) target = content.displays.firstObject;
            if (!target) return 0;

            pid_t myPid = getpid();
            NSMutableArray<SCWindow *> *ownWindows = [NSMutableArray array];
            for (SCWindow *win in content.windows) {
                SCRunningApplication *app = win.owningApplication;
                if (app && app.processID == myPid) [ownWindows addObject:win];
            }
            SCContentFilter *filter = [[SCContentFilter alloc] initWithDisplay:target excludingWindows:ownWindows];
            if (!filter) return 0;

            SCStreamConfiguration *config = [[SCStreamConfiguration alloc] init];
            config.width = (size_t)w;
            config.height = (size_t)h;
            if (@available(macOS 14.0, *)) config.captureResolution = SCCaptureResolutionBest;
            config.showsCursor = NO;
            config.pixelFormat = kCVPixelFormatType_32BGRA;
            config.minimumFrameInterval = CMTimeMake(1, fps > 0 ? fps : 30);
            config.queueDepth = 3;
            config.sourceRect = CGRectMake((double)(x - leftPx) / scale, (double)(y - topPx) / scale,
                                           (double)w / scale, (double)h / scale);

            int64_t frameBytes = (int64_t)w * (int64_t)h * 4;
            int32_t slots = (int32_t)(YsmRegionRingBudgetBytes / frameBytes);
            slots = MAX(3, MIN(slots, 60));
            YsmRegionStream *out = [[YsmRegionStream alloc] initWithWidth:w height:h slotCount:slots];
            if (!out || ![out hasBuffer]) return 0;
            NSError *addErr = nil;
            SCStream *stream = [[SCStream alloc] initWithFilter:filter configuration:config delegate:out];
            out.stream = stream;
            if (![stream addStreamOutput:out type:SCStreamOutputTypeScreen sampleHandlerQueue:out.queue error:&addErr]) {
                if (errBuf && errLen > 0 && addErr) {
                    strncpy(errBuf, addErr.localizedDescription.UTF8String, errLen - 1);
                    errBuf[errLen - 1] = '\0';
                }
                return 0;
            }
            dispatch_semaphore_t startSem = dispatch_semaphore_create(0);
            __block NSError *startErr = nil;
            [stream startCaptureWithCompletionHandler:^(NSError * _Nullable error) {
                startErr = error; dispatch_semaphore_signal(startSem);
            }];
            dispatch_semaphore_wait(startSem, dispatch_time(DISPATCH_TIME_NOW, 8 * NSEC_PER_SEC));
            if (startErr) {
                if (errBuf && errLen > 0) {
                    strncpy(errBuf, startErr.localizedDescription.UTF8String, errLen - 1);
                    errBuf[errLen - 1] = '\0';
                }
                return 0;
            }
            gRegionStream = out;
            return 1;
        }
        if (errBuf && errLen > 0) strncpy(errBuf, "ScreenCaptureKit requires macOS 14+", errLen - 1);
        return 0;
    }
}

void ysm_region_stream_stop(void)
{
    @autoreleasepool {
        YsmRegionStream *s = gRegionStream;
        gRegionStream = nil;
        if (!s) return;
        dispatch_semaphore_t sem = dispatch_semaphore_create(0);
        [s.stream stopCaptureWithCompletionHandler:^(NSError * _Nullable error) {
            (void)error; dispatch_semaphore_signal(sem);
        }];
        dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 3 * NSEC_PER_SEC));
        s.stream = nil;
    }
}

// 1 = frame copied, 0 = no new frame within timeoutMs (screen idle), -1 = stream stopped/failed.
int32_t ysm_region_stream_read_next(uint8_t *dst, int32_t dstStride, int32_t timeoutMs, uint64_t *outFrameId)
{
    @autoreleasepool {
        YsmRegionStream *s = gRegionStream;
        if (!s || !dst) return -1;
        return [s readNextInto:dst stride:dstStride timeoutMs:timeoutMs outId:outFrameId];
    }
}

void ysm_region_stream_stats(uint64_t *written, uint64_t *read, uint64_t *dropped, uint64_t *latest, uint64_t *mismatch)
{
    @autoreleasepool {
        YsmRegionStream *s = gRegionStream;
        if (!s) return;
        [s getStats:written read:read dropped:dropped latest:latest mismatch:mismatch];
    }
}

void ysm_free_buffer(uint8_t *p) { free(p); }

#pragma mark - Permissions

int32_t ysm_screen_capture_permission(void)
{
    @autoreleasepool {
        if (@available(macOS 10.15, *)) return (int32_t)CGPreflightScreenCaptureAccess();
        return 1;
    }
}

void ysm_request_screen_capture_permission(void)
{
    @autoreleasepool {
        if (@available(macOS 10.15, *)) CGRequestScreenCaptureAccess();
    }
}

int32_t ysm_accessibility_permission(void)
{
    @autoreleasepool { return (int32_t)AXIsProcessTrusted(); }
}

void ysm_request_accessibility_permission(void)
{
    @autoreleasepool {
        NSDictionary *opts = @{ (__bridge id)kAXTrustedCheckOptionPrompt: @YES };
        AXIsProcessTrustedWithOptions((CFDictionaryRef)opts);
    }
}

#pragma mark - Clipboard (NSPasteboard)

int32_t ysm_clipboard_set_png(const uint8_t *pngBytes, int32_t length)
{
    @autoreleasepool {
        NSData *data = [NSData dataWithBytes:pngBytes length:(NSUInteger)length];
        if (!data) return 0;
        NSPasteboard *pb = [NSPasteboard generalPasteboard];
        [pb clearContents];
        return [pb setData:data forType:NSPasteboardTypePNG] ? 1 : 0;
    }
}

int32_t ysm_clipboard_set_text(const char *utf8)
{
    @autoreleasepool {
        NSString *s = [NSString stringWithUTF8String:utf8];
        if (!s) return 0;
        NSPasteboard *pb = [NSPasteboard generalPasteboard];
        [pb clearContents];
        return [pb setString:s forType:NSPasteboardTypeString] ? 1 : 0;
    }
}

int32_t ysm_clipboard_set_file_drop(const char **paths, int32_t count)
{
    @autoreleasepool {
        if (!paths || count <= 0) return 0;
        NSMutableArray<NSURL *> *urls = [NSMutableArray arrayWithCapacity:(NSUInteger)count];
        for (int32_t i = 0; i < count; i++) {
            if (!paths[i]) continue;
            NSString *p = [NSString stringWithUTF8String:paths[i]];
            if (!p || p.length == 0) continue;
            NSURL *u = [NSURL fileURLWithPath:p];
            if (u) [urls addObject:u];
        }
        if (urls.count == 0) return 0;
        NSPasteboard *pb = [NSPasteboard generalPasteboard];
        [pb clearContents];
        return [pb writeObjects:urls] ? 1 : 0;
    }
}

char *ysm_clipboard_get_text(void)
{
    @autoreleasepool {
        NSString *s = [[NSPasteboard generalPasteboard] stringForType:NSPasteboardTypeString];
        if (!s) return NULL;
        const char *u = s.UTF8String;
        if (!u) return NULL;
        size_t len = strlen(u) + 1;
        char *copy = (char *)malloc(len);
        if (copy) memcpy(copy, u, len);
        return copy;
    }
}

void ysm_free_string(char *p) { free(p); }

uint32_t ysm_clipboard_sequence(void)
{
    @autoreleasepool {
        return (uint32_t)[[NSPasteboard generalPasteboard] changeCount];
    }
}

#pragma mark - Clipboard read helpers

int32_t ysm_clipboard_has_image(void)
{
    @autoreleasepool {
        NSPasteboard *pb = [NSPasteboard generalPasteboard];
        NSArray<NSPasteboardType> *types = pb.types;
        if ([types containsObject:NSPasteboardTypePNG] || [types containsObject:NSPasteboardTypeTIFF]) return 1;
        for (NSString *t in types) {
            if ([t.lowercaseString containsString:@"png"] || [t.lowercaseString containsString:@"tiff"]
                || [t.lowercaseString containsString:@"jpeg"] || [t.lowercaseString containsString:@"image"]) return 1;
        }
        return 0;
    }
}

uint8_t *ysm_clipboard_get_png(int32_t *outLen)
{
    @autoreleasepool {
        if (outLen) *outLen = 0;
        NSPasteboard *pb = [NSPasteboard generalPasteboard];
        NSData *png = [pb dataForType:NSPasteboardTypePNG];
        if (!png || png.length == 0) {
            NSArray<NSPasteboardType> *types = pb.types;
            for (NSString *t in types) {
                if ([t.lowercaseString containsString:@"png"]) { png = [pb dataForType:t]; break; }
            }
        }
        if ((!png || png.length == 0)) {
            NSData *tiff = [pb dataForType:NSPasteboardTypeTIFF];
            if (tiff && tiff.length > 0) {
                NSBitmapImageRep *rep = [NSBitmapImageRep imageRepWithData:tiff];
                if (rep) png = [rep representationUsingType:NSBitmapImageFileTypePNG properties:@{}];
            }
        }
        if (!png || png.length == 0) {
            // Fall back to any image-bearing type decoded through NSImage.
            NSData *any = nil;
            for (NSString *t in pb.types) {
                if ([t.lowercaseString containsString:@"image"] || [t.lowercaseString containsString:@"jpeg"] || [t.lowercaseString containsString:@"jpg"]) {
                    any = [pb dataForType:t];
                    if (any && any.length > 0) break;
                }
            }
            if (any && any.length > 0) {
                NSImage *img = [[NSImage alloc] initWithData:any];
                if (img) {
                    CGImageRef cg = [img CGImageForProposedRect:NULL context:nil hints:nil];
                    if (cg) {
                        NSBitmapImageRep *rep = [[NSBitmapImageRep alloc] initWithCGImage:cg];
                        if (rep) png = [rep representationUsingType:NSBitmapImageFileTypePNG properties:@{}];
                    }
                }
            }
        }
        if (!png || png.length == 0) return NULL;
        size_t len = png.length;
        uint8_t *buf = (uint8_t *)malloc(len);
        if (!buf) return NULL;
        memcpy(buf, png.bytes, len);
        if (outLen) *outLen = (int32_t)len;
        return buf;
    }
}

char *ysm_clipboard_get_html(void)
{
    @autoreleasepool {
        NSPasteboard *pb = [NSPasteboard generalPasteboard];
        NSString *s = [pb stringForType:NSPasteboardTypeHTML];
        if (!s) s = [pb stringForType:@"public.html"];
        if (!s) return NULL;
        const char *u = s.UTF8String;
        if (!u) return NULL;
        size_t len = strlen(u) + 1;
        char *copy = (char *)malloc(len);
        if (copy) memcpy(copy, u, len);
        return copy;
    }
}

#pragma mark - Global hotkeys (CGEventTap; independent of Avalonia/NSApplication event loop)

typedef void (*YsmHotKeyCallback)(uint32_t id);
static YsmHotKeyCallback g_hotKeyCallback = NULL;
static CFMachPortRef g_hotKeyTap = NULL;
static __weak NSWindow *g_overlayWindow = nil;
static __weak NSWindow *g_textInputOverlay = nil;
static NSRunningApplication *g_textInputPreviousApp = nil;
static BOOL g_textInputPreviousCanBecomeKey = NO;
static uint32_t g_hotKeyRefSeq = 1;

typedef struct YsmHotKeyDef { uint32_t refValue; uint32_t id; uint32_t modifiers; uint32_t keyCode; int active; } YsmHotKeyDef;
static YsmHotKeyDef g_hotKeys[64];
static pthread_mutex_t g_hotKeyLock = PTHREAD_MUTEX_INITIALIZER;

static uint32_t YsmFlagsToCarbon(CGEventFlags flags)
{
    // Carbon modifier masks: cmdKey=256, shiftKey=512, optionKey=2048, controlKey=4096.
    uint32_t m = 0;
    if (flags & kCGEventFlagMaskCommand) m |= 256;
    if (flags & kCGEventFlagMaskShift) m |= 512;
    if (flags & kCGEventFlagMaskAlternate) m |= 2048;
    if (flags & kCGEventFlagMaskControl) m |= 4096;
    return m;
}

static CGEventRef YsmHotKeyTapCallback(CGEventTapProxy proxy, CGEventType type, CGEventRef event, void *userData)
{
    if (type == kCGEventTapDisabledByTimeout || type == kCGEventTapDisabledByUserInput) {
        if (g_hotKeyTap) CGEventTapEnable(g_hotKeyTap, true);
        return event;
    }
    // While the capture/long-scroll overlay is visible the app stays inactive (the foreground
    // app keeps focus and its traffic lights stay lit); forward keyboard events directly into
    // the overlay window and swallow them so they never leak into the foreground app.
    NSWindow *overlay = g_overlayWindow;
    if (overlay && overlay.isVisible) {
        // 文字编辑期间遮罩会临时激活并成为 key window：让按键走系统正常派发链，
        // 输入法（中文候选窗/上屏）才能绑定到真正的 key window 与第一响应者。
        if (g_textInputOverlay == overlay) return event;
        if (type == kCGEventKeyDown || type == kCGEventKeyUp || type == kCGEventFlagsChanged) {
            NSEvent *ne = [NSEvent eventWithCGEvent:event];
            if (ne) [overlay sendEvent:ne];
            // Never swallow modifier state changes: the foreground app and other event taps
            // (e.g. Quicker) track key up through flagsChanged. Dropping Shift/Cmd releases while
            // the overlay is visible leaves those apps believing the modifier is still held.
            if (type == kCGEventFlagsChanged) return event;
            return NULL;
        }
    }
    if (type != kCGEventKeyDown) return event;
    CGKeyCode key = (CGKeyCode)CGEventGetIntegerValueField(event, kCGKeyboardEventKeycode);
    uint32_t mods = YsmFlagsToCarbon(CGEventGetFlags(event));
    pthread_mutex_lock(&g_hotKeyLock);
    for (int i = 0; i < 64; i++) {
        if (g_hotKeys[i].active && g_hotKeys[i].keyCode == key && g_hotKeys[i].modifiers == mods) {
            YsmHotKeyCallback cb = g_hotKeyCallback;
            uint32_t id = g_hotKeys[i].id;
            pthread_mutex_unlock(&g_hotKeyLock);
            if (cb) cb(id);
            // 用户注册的全局热键不再转发给前台应用：返回 NULL 吞掉事件，
            // 前台应用收不到这次按键（截图热键打进聊天框/编辑器的问题）。
            return NULL;
        }
    }
    pthread_mutex_unlock(&g_hotKeyLock);
    return event;
}

int32_t ysm_hotkey_init(YsmHotKeyCallback cb)
{
    g_hotKeyCallback = cb;
    if (g_hotKeyTap) return 1;
    CGEventMask mask = CGEventMaskBit(kCGEventKeyDown) | CGEventMaskBit(kCGEventKeyUp) | CGEventMaskBit(kCGEventFlagsChanged);
    // kCGEventTapOptionDefault（可修改 tap）：回调返回 NULL 时事件被吞掉，
    // 全局热键不会泄漏到前台应用。ListenOnly 只能监听、无法拦截。
    g_hotKeyTap = CGEventTapCreate(kCGHIDEventTap, kCGHeadInsertEventTap, kCGEventTapOptionDefault,
                                   mask, &YsmHotKeyTapCallback, NULL);
    if (!g_hotKeyTap) return 0;
    CFRunLoopSourceRef src = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, g_hotKeyTap, 0);
    if (!src) { CFRelease(g_hotKeyTap); g_hotKeyTap = NULL; return 0; }
    CFRunLoopAddSource(CFRunLoopGetMain(), src, kCFRunLoopDefaultMode);
    CFRelease(src);
    CGEventTapEnable(g_hotKeyTap, true);
    return 1;
}

int32_t ysm_hotkey_register(uint32_t hotkeyId, uint32_t modifiers, uint32_t keyCode, uint32_t *outRef)
{
    pthread_mutex_lock(&g_hotKeyLock);
    for (int i = 0; i < 64; i++) {
        if (!g_hotKeys[i].active) {
            uint32_t ref = g_hotKeyRefSeq++;
            g_hotKeys[i] = (YsmHotKeyDef){ ref, hotkeyId, modifiers, keyCode, 1 };
            if (outRef) *outRef = ref;
            pthread_mutex_unlock(&g_hotKeyLock);
            return 1;
        }
    }
    pthread_mutex_unlock(&g_hotKeyLock);
    return 0;
}

int32_t ysm_hotkey_unregister(uint32_t ref)
{
    pthread_mutex_lock(&g_hotKeyLock);
    for (int i = 0; i < 64; i++) {
        if (g_hotKeys[i].active && g_hotKeys[i].refValue == ref) {
            g_hotKeys[i].active = 0;
            pthread_mutex_unlock(&g_hotKeyLock);
            return 1;
        }
    }
    pthread_mutex_unlock(&g_hotKeyLock);
    return 0;
}

#pragma mark - Recording input monitor (keycap / mouse ripple, listen-only)

typedef void (*YsmRecordInputCallback)(int32_t kind, int32_t a, int32_t b, double x, double y);
static YsmRecordInputCallback g_recordInputCallback = NULL;
static CFMachPortRef g_recordInputTap = NULL;

enum {
    YsmRecordKindKeyDown = 1,
    YsmRecordKindKeyUp = 2,
    YsmRecordKindMouseDown = 3,
    YsmRecordKindMouseUp = 4,
    YsmRecordKindMouseMove = 5,
    YsmRecordKindMouseWheel = 6,
};

// mac keyCode (kVK_*) -> Windows virtual-key code used by RecordFlow's keycap builder.
static int32_t YsmWinVkFromMacKeyCode(CGKeyCode kc)
{
    switch (kc) {
        case 0: return 0x41; case 11: return 0x42; case 8: return 0x43; case 2: return 0x44;
        case 14: return 0x45; case 3: return 0x46; case 5: return 0x47; case 4: return 0x48;
        case 34: return 0x49; case 38: return 0x4A; case 40: return 0x4B; case 37: return 0x4C;
        case 46: return 0x4D; case 45: return 0x4E; case 31: return 0x4F; case 35: return 0x50;
        case 12: return 0x51; case 15: return 0x52; case 1: return 0x53; case 17: return 0x54;
        case 32: return 0x55; case 9: return 0x56; case 13: return 0x57; case 7: return 0x58;
        case 16: return 0x59; case 6: return 0x5A;
        case 29: return 0x30; case 18: return 0x31; case 19: return 0x32; case 20: return 0x33;
        case 21: return 0x34; case 23: return 0x35; case 22: return 0x36; case 26: return 0x37;
        case 28: return 0x38; case 25: return 0x39;
        case 122: return 0x70; case 120: return 0x71; case 99: return 0x72; case 118: return 0x73;
        case 96: return 0x74; case 97: return 0x75; case 98: return 0x76; case 100: return 0x77;
        case 101: return 0x78; case 109: return 0x79; case 103: return 0x7A; case 111: return 0x7B;
        case 49: return 0x20;   // space
        case 48: return 0x09;   // tab
        case 36: case 76: return 0x0D; // return / keypad enter
        case 53: return 0x1B;   // esc
        case 51: return 0x08;   // delete (backspace)
        case 117: return 0x2E;  // forward delete
        case 115: return 0x24;  // home
        case 119: return 0x23;  // end
        case 116: return 0x21;  // page up
        case 121: return 0x22;  // page down
        case 123: return 0x25;  // left
        case 126: return 0x26;  // up
        case 124: return 0x27;  // right
        case 125: return 0x28;  // down
        case 41: return 0xBA; case 24: return 0xBB; case 43: return 0xBC; case 27: return 0xBD;
        case 47: return 0xBE; case 44: return 0xBF; case 50: return 0xC0; case 33: return 0xDB;
        case 42: return 0xDC; case 30: return 0xDD; case 39: return 0xDE;
        case 82: return 0x60; case 83: return 0x61; case 84: return 0x62; case 85: return 0x63;
        case 86: return 0x64; case 87: return 0x65; case 88: return 0x66; case 89: return 0x67;
        case 91: return 0x68; case 92: return 0x69; case 67: return 0x6A; case 69: return 0x6B;
        case 78: return 0x6D; case 75: return 0x6E; case 65: return 0x6F; case 71: return 0x90;
        // Modifiers follow yuSnip's semantic mapping: ⌘ -> Ctrl, ⌃ -> Win/Control.
        case 55: case 54: return 0x11; // command -> VK_CONTROL
        case 56: case 60: return 0x10; // shift
        case 58: case 61: return 0x12; // option
        case 59: case 62: return 0x5B; // control -> VK_LWIN
        case 57: return 0x14;          // caps lock
        case 114: return 0x2D;         // help/insert
        default: return 0;
    }
}

static uint32_t YsmModifierMaskForMacKeyCode(CGKeyCode kc)
{
    switch (kc) {
        case 55: case 54: return kCGEventFlagMaskCommand;
        case 56: case 60: return kCGEventFlagMaskShift;
        case 58: case 61: return kCGEventFlagMaskAlternate;
        case 59: case 62: return kCGEventFlagMaskControl;
        case 57: return kCGEventFlagMaskAlphaShift;
        default: return 0;
    }
}

static CGEventRef YsmRecordInputTapCallback(CGEventTapProxy proxy, CGEventType type, CGEventRef event, void *userData)
{
    if (type == kCGEventTapDisabledByTimeout || type == kCGEventTapDisabledByUserInput) {
        if (g_recordInputTap) CGEventTapEnable(g_recordInputTap, true);
        return event;
    }
    YsmRecordInputCallback cb = g_recordInputCallback;
    if (!cb) return event;

    switch (type) {
        case kCGEventKeyDown:
        case kCGEventKeyUp: {
            CGKeyCode kc = (CGKeyCode)CGEventGetIntegerValueField(event, kCGKeyboardEventKeycode);
            int32_t vk = YsmWinVkFromMacKeyCode(kc);
            if (vk) cb(type == kCGEventKeyDown ? YsmRecordKindKeyDown : YsmRecordKindKeyUp, vk, 0, 0, 0);
            break;
        }
        case kCGEventFlagsChanged: {
            CGKeyCode kc = (CGKeyCode)CGEventGetIntegerValueField(event, kCGKeyboardEventKeycode);
            int32_t vk = YsmWinVkFromMacKeyCode(kc);
            uint32_t mask = YsmModifierMaskForMacKeyCode(kc);
            if (vk && mask) {
                bool down = (CGEventGetFlags(event) & mask) != 0;
                cb(down ? YsmRecordKindKeyDown : YsmRecordKindKeyUp, vk, 0, 0, 0);
            }
            break;
        }
        case kCGEventLeftMouseDown:
        case kCGEventRightMouseDown:
        case kCGEventOtherMouseDown:
        case kCGEventLeftMouseUp:
        case kCGEventRightMouseUp:
        case kCGEventOtherMouseUp: {
            CGPoint p = CGEventGetLocation(event);
            int32_t button = 0;
            if (type == kCGEventRightMouseDown || type == kCGEventRightMouseUp) {
                button = 1;
            } else if (type == kCGEventOtherMouseDown || type == kCGEventOtherMouseUp) {
                int64_t raw = CGEventGetIntegerValueField(event, kCGMouseEventButtonNumber);
                if (raw != 2) break; // middle button only; side buttons are ignored
                button = 2;
            }
            bool down = type == kCGEventLeftMouseDown || type == kCGEventRightMouseDown || type == kCGEventOtherMouseDown;
            cb(down ? YsmRecordKindMouseDown : YsmRecordKindMouseUp, button, 0, p.x, p.y);
            break;
        }
        case kCGEventMouseMoved:
        case kCGEventLeftMouseDragged:
        case kCGEventRightMouseDragged:
        case kCGEventOtherMouseDragged: {
            CGPoint p = CGEventGetLocation(event);
            cb(YsmRecordKindMouseMove, 0, 0, p.x, p.y);
            break;
        }
        case kCGEventScrollWheel: {
            CGPoint p = CGEventGetLocation(event);
            int32_t dy = (int32_t)CGEventGetIntegerValueField(event, kCGScrollWheelEventPointDeltaAxis1);
            if (dy == 0) dy = (int32_t)CGEventGetIntegerValueField(event, kCGScrollWheelEventDeltaAxis1);
            if (dy != 0) cb(YsmRecordKindMouseWheel, dy, 0, p.x, p.y);
            break;
        }
        default:
            break;
    }
    return event;
}

int32_t ysm_record_input_start(YsmRecordInputCallback cb)
{
    g_recordInputCallback = cb;
    if (g_recordInputTap) return 1;
    CGEventMask keyMask = CGEventMaskBit(kCGEventKeyDown) | CGEventMaskBit(kCGEventKeyUp)
        | CGEventMaskBit(kCGEventFlagsChanged);
    CGEventMask mouseMask = CGEventMaskBit(kCGEventLeftMouseDown) | CGEventMaskBit(kCGEventLeftMouseUp)
        | CGEventMaskBit(kCGEventRightMouseDown) | CGEventMaskBit(kCGEventRightMouseUp)
        | CGEventMaskBit(kCGEventOtherMouseDown) | CGEventMaskBit(kCGEventOtherMouseUp)
        | CGEventMaskBit(kCGEventMouseMoved) | CGEventMaskBit(kCGEventLeftMouseDragged)
        | CGEventMaskBit(kCGEventRightMouseDragged) | CGEventMaskBit(kCGEventOtherMouseDragged)
        | CGEventMaskBit(kCGEventScrollWheel);
    g_recordInputTap = CGEventTapCreate(kCGHIDEventTap, kCGHeadInsertEventTap, kCGEventTapOptionListenOnly,
                                        keyMask | mouseMask, &YsmRecordInputTapCallback, NULL);
    if (!g_recordInputTap) return 0;
    CFRunLoopSourceRef src = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, g_recordInputTap, 0);
    if (!src) { CFRelease(g_recordInputTap); g_recordInputTap = NULL; return 0; }
    CFRunLoopAddSource(CFRunLoopGetMain(), src, kCFRunLoopDefaultMode);
    CFRelease(src);
    CGEventTapEnable(g_recordInputTap, true);
    return 1;
}

void ysm_record_input_stop(void)
{
    if (g_recordInputTap) {
        CGEventTapEnable(g_recordInputTap, false);
        CFMachPortInvalidate(g_recordInputTap);
        CFRelease(g_recordInputTap);
        g_recordInputTap = NULL;
    }
    g_recordInputCallback = NULL;
}

#pragma mark - Global right-click monitor (for click-through stickers)

typedef int32_t (*YsmRightClickCallback)(double x, double y);
static YsmRightClickCallback g_rightClickCallback = NULL;
static CFMachPortRef g_rightClickTap = NULL;
static id g_rightClickMonitor = nil;
static int32_t g_rightClickConsumes = 0;

static CGPoint YsmCurrentCursorGlobalTopLeft(void)
{
    CGEventRef ev = CGEventCreate(NULL);
    CGPoint p = ev ? CGEventGetLocation(ev) : CGPointZero;
    if (ev) CFRelease(ev);
    return p;
}

static CGEventRef YsmRightClickTapCallback(CGEventTapProxy proxy, CGEventType type, CGEventRef event, void *userData)
{
    if (type == kCGEventTapDisabledByTimeout || type == kCGEventTapDisabledByUserInput) {
        if (g_rightClickTap) CGEventTapEnable(g_rightClickTap, true);
        return event;
    }
    if (type != kCGEventRightMouseDown) return event;
    YsmRightClickCallback cb = g_rightClickCallback;
    if (!cb) return event;
    // CGEventGetLocation is in global display points with top-left origin of the primary display,
    // matching Avalonia's macOS screen coordinate space.
    CGPoint p = CGEventGetLocation(event);
    return (g_rightClickConsumes && cb((double)p.x, (double)p.y)) ? NULL : event;
}

int32_t ysm_right_click_monitor_start(YsmRightClickCallback cb)
{
    g_rightClickCallback = cb;
    if (g_rightClickTap || g_rightClickMonitor) return g_rightClickConsumes ? 2 : 1;
    CGEventMask mask = CGEventMaskBit(kCGEventRightMouseDown);
    // An active tap can swallow the event (matching the Windows low-level hook), but needs
    // Accessibility trust. Fall back to a listen-only tap, then to NSEvent's global monitor.
    g_rightClickTap = CGEventTapCreate(kCGHIDEventTap, kCGHeadInsertEventTap, kCGEventTapOptionDefault,
                                       mask, &YsmRightClickTapCallback, NULL);
    if (g_rightClickTap) {
        g_rightClickConsumes = 1;
    } else {
        g_rightClickTap = CGEventTapCreate(kCGHIDEventTap, kCGHeadInsertEventTap, kCGEventTapOptionListenOnly,
                                           mask, &YsmRightClickTapCallback, NULL);
        if (g_rightClickTap) g_rightClickConsumes = 0;
    }
    if (g_rightClickTap) {
        CFRunLoopSourceRef src = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, g_rightClickTap, 0);
        if (!src) { CFRelease(g_rightClickTap); g_rightClickTap = NULL; return 0; }
        CFRunLoopAddSource(CFRunLoopGetMain(), src, kCFRunLoopDefaultMode);
        CFRelease(src);
        CGEventTapEnable(g_rightClickTap, true);
        return g_rightClickConsumes ? 2 : 1;
    }
    g_rightClickMonitor = [NSEvent addGlobalMonitorForEventsMatchingMask:NSEventMaskRightMouseDown
                                                                  handler:^(NSEvent *event) {
        YsmRightClickCallback c = g_rightClickCallback;
        if (!c) return;
        CGPoint p = YsmCurrentCursorGlobalTopLeft();
        c((double)p.x, (double)p.y);
    }];
    if (g_rightClickMonitor) { g_rightClickConsumes = 0; return 1; }
    return 0;
}

void ysm_right_click_monitor_stop(void)
{
    if (g_rightClickTap) {
        CGEventTapEnable(g_rightClickTap, false);
        CFMachPortInvalidate(g_rightClickTap);
        CFRelease(g_rightClickTap);
        g_rightClickTap = NULL;
    }
    if (g_rightClickMonitor) {
        [NSEvent removeMonitor:g_rightClickMonitor];
        g_rightClickMonitor = nil;
    }
    g_rightClickConsumes = 0;
    g_rightClickCallback = NULL;
}

#pragma mark - Window helpers (NSWindow for Avalonia NSWindow handles)

void ysm_window_set_level(void *nsWindow, int32_t level)
{
    @autoreleasepool {
        NSWindow *w = YsmGetNSWindow(nsWindow);
        if (w) [w setLevel:(NSWindowLevel)level];
    }
}

void ysm_window_set_click_through(void *nsWindow, int32_t enabled)
{
    @autoreleasepool {
        NSWindow *w = YsmGetNSWindow(nsWindow);
        if (w) [w setIgnoresMouseEvents:enabled != 0];
    }
}

void ysm_window_set_non_activating(void *nsWindow, int32_t enabled)
{
    @autoreleasepool {
        NSWindow *w = YsmGetNSWindow(nsWindow);
        if (!w) return;
        if (enabled) {
            // Keep the previously active app active/focused: click-drag/overlay windows must not
            // activate yuSnip or steal key window (traffic lights would flash gray).
            if ([w respondsToSelector:@selector(_setPreventsActivation:)]) [w _setPreventsActivation:YES];
            if ([w respondsToSelector:@selector(_setAvoidsActivation:)]) [w _setAvoidsActivation:YES];
        }
        NSWindowCollectionBehavior behavior = [w collectionBehavior];
        if (enabled) behavior |= NSWindowCollectionBehaviorCanJoinAllSpaces | NSWindowCollectionBehaviorIgnoresCycle;
        [w setCollectionBehavior:behavior];
    }
}

void ysm_window_set_alpha(void *nsWindow, double alpha)
{
    @autoreleasepool {
        NSWindow *w = YsmGetNSWindow(nsWindow);
        if (w) [w setAlphaValue:(CGFloat)alpha];
    }
}

void ysm_activate_app(void)
{
    @autoreleasepool {
        [NSApp setActivationPolicy:NSApplicationActivationPolicyAccessory];
        [NSApp activateIgnoringOtherApps:YES];
    }
}

void ysm_beep(void)
{
    @autoreleasepool { NSBeep(); }
}
#pragma mark - System audio capture (ScreenCaptureKit, macOS 13+)

// ScreenCaptureKit audio capture is gated behind macOS 13.0 APIs (SCStreamOutputTypeAudio,
// SCStreamConfiguration.capturesAudio/sampleRate/channelCount/excludesCurrentProcessAudio all
// carry API_AVAILABLE(macos(13.0)) in the SDK).  Streams interleaved float32 stereo at 48 kHz
// into a POSIX FIFO consumed by FFmpeg as a second input.
static void YsmSetErr(char *errBuf, int32_t errLen, NSString *msg)
{
    if (!errBuf || errLen <= 0) return;
    const char *u = msg.UTF8String ?: "";
    strncpy(errBuf, u, (size_t)errLen - 1);
    errBuf[errLen - 1] = '\0';
}

static uint64_t gSysAudioBytesWritten = 0;
static uint64_t gSysAudioFrames = 0;
static uint64_t gSysAudioOverruns = 0;

int32_t ysm_system_audio_available(void)
{
    if (@available(macOS 13.0, *)) return 1;
    return 0;
}

uint64_t ysm_system_audio_bytes_written(void) { return gSysAudioBytesWritten; }
uint64_t ysm_system_audio_frames_captured(void) { return gSysAudioFrames; }
uint64_t ysm_system_audio_overruns(void) { return gSysAudioOverruns; }

@interface YsmSystemAudioCapture : NSObject <SCStreamOutput, SCStreamDelegate>
@property (nonatomic, strong) SCStream *stream;
@property (nonatomic, strong) dispatch_queue_t queue;
- (uint64_t)bytesWritten;
- (uint64_t)framesCaptured;
- (uint64_t)overruns;
- (BOOL)failed;
- (NSString *)failureMessage;
- (instancetype)initWithFifoPath:(const char *)path sampleRate:(int32_t)sampleRate channels:(int32_t)channels;
- (BOOL)startWriter;
- (void)stopCaptureAndWriter;
@end

@implementation YsmSystemAudioCapture {
    pthread_mutex_t _lock;
    pthread_cond_t _cond;
    uint8_t *_ring;
    size_t _cap, _readPos, _writePos, _len;
    BOOL _stop;
    BOOL _writerStarted;
    pthread_t _writerThread;
    char _fifoPath[PATH_MAX];
    int32_t _sampleRate;
    int32_t _channels;
    uint64_t _bytesWritten;
    uint64_t _framesCaptured;
    uint64_t _overruns;
    uint64_t _callbacks;
    BOOL _failed;
    BOOL _loggedFormat;
    char _failureBuf[512];
}

- (instancetype)initWithFifoPath:(const char *)path sampleRate:(int32_t)sampleRate channels:(int32_t)channels
{
    if ((self = [super init])) {
        _sampleRate = sampleRate > 0 ? sampleRate : 48000;
        _channels = channels > 0 ? channels : 2;
        _cap = (size_t)_sampleRate * (size_t)_channels * sizeof(float) * 2;  // ~2s at 48k stereo
        _ring = (uint8_t *)malloc(_cap);
        if (!_ring) return nil;
        _readPos = _writePos = _len = 0;
        _stop = NO;
        _writerStarted = NO;
        _failed = NO;
        _failureBuf[0] = '\0';
        pthread_mutex_init(&_lock, NULL);
        pthread_cond_init(&_cond, NULL);
        _queue = dispatch_queue_create("top.yusnip.system-audio", DISPATCH_QUEUE_SERIAL);
        memset(_fifoPath, 0, sizeof(_fifoPath));
        if (path) strncpy(_fifoPath, path, sizeof(_fifoPath) - 1);
    }
    return self;
}

- (void)dealloc
{
    if (_ring) free(_ring);
    pthread_mutex_destroy(&_lock);
    pthread_cond_destroy(&_cond);
}

- (BOOL)failed { pthread_mutex_lock(&_lock); BOOL f = _failed; pthread_mutex_unlock(&_lock); return f; }
- (uint64_t)bytesWritten { pthread_mutex_lock(&_lock); uint64_t v = _bytesWritten; pthread_mutex_unlock(&_lock); return v; }
- (uint64_t)framesCaptured { pthread_mutex_lock(&_lock); uint64_t v = _framesCaptured; pthread_mutex_unlock(&_lock); return v; }
- (uint64_t)overruns { pthread_mutex_lock(&_lock); uint64_t v = _overruns; pthread_mutex_unlock(&_lock); return v; }
- (NSString *)failureMessage
{
    pthread_mutex_lock(&_lock);
    NSString *s = _failureBuf[0] ? [NSString stringWithUTF8String:_failureBuf] : @"system audio capture failed";
    pthread_mutex_unlock(&_lock);
    return s;
}

- (void)setFailure:(const char *)msg
{
    pthread_mutex_lock(&_lock);
    _failed = YES;
    if (msg) {
        strncpy(_failureBuf, msg, sizeof(_failureBuf) - 1);
        _failureBuf[sizeof(_failureBuf) - 1] = '\0';
    }
    pthread_cond_broadcast(&_cond);
    pthread_mutex_unlock(&_lock);
}

- (void)pushPCM:(const float *)samples frames:(size_t)frames
{
    if (!samples || frames == 0) return;
    size_t bytes = frames * 2 * sizeof(float);
    pthread_mutex_lock(&_lock);
    if (bytes > _cap) {
        size_t dropFrames = (bytes - _cap) / (2 * sizeof(float)) + 1;
        samples += dropFrames * 2;
        frames -= dropFrames;
        bytes = frames * 2 * sizeof(float);
    }
    if (_len + bytes > _cap) {
        size_t drop = _len + bytes - _cap;
        _readPos = (_readPos + drop) % _cap;
        _len -= drop;
        _overruns++;
    }
    size_t first = MIN(bytes, _cap - _writePos);
    memcpy(_ring + _writePos, samples, first);
    if (bytes > first) memcpy(_ring, (const uint8_t *)samples + first, bytes - first);
    _writePos = (_writePos + bytes) % _cap;
    _len += bytes;
    _framesCaptured += frames;
    pthread_cond_signal(&_cond);
    pthread_mutex_unlock(&_lock);
}

- (void)handleSampleBuffer:(CMSampleBufferRef)sampleBuffer
{
    if (!sampleBuffer || !CMSampleBufferIsValid(sampleBuffer)) return;
    CMFormatDescriptionRef fmt = CMSampleBufferGetFormatDescription(sampleBuffer);
    if (!fmt) return;
    const AudioStreamBasicDescription *asbd = CMAudioFormatDescriptionGetStreamBasicDescription((CMAudioFormatDescriptionRef)fmt);
    if (!asbd) return;
    if (asbd->mFormatID != kAudioFormatLinearPCM) return;
    BOOL isFloat = (asbd->mFormatFlags & kAudioFormatFlagIsFloat) != 0;
    UInt32 bits = asbd->mBitsPerChannel;
    if (!(isFloat && bits == 32) && !(!isFloat && bits == 16)) return;

    size_t needed = 0;
    OSStatus st = CMSampleBufferGetAudioBufferListWithRetainedBlockBuffer(
        sampleBuffer, &needed, NULL, 0, NULL, NULL,
        kCMSampleBufferFlag_AudioBufferList_Assure16ByteAlignment, NULL);
    if (st != noErr || needed == 0) return;
    AudioBufferList *abl = (AudioBufferList *)malloc(needed);
    if (!abl) return;
    CMBlockBufferRef block = NULL;
    st = CMSampleBufferGetAudioBufferListWithRetainedBlockBuffer(
        sampleBuffer, NULL, abl, needed, NULL, NULL,
        kCMSampleBufferFlag_AudioBufferList_Assure16ByteAlignment, &block);
    if (st == noErr && abl->mNumberBuffers > 0) {
        UInt32 srcChannels = asbd->mChannelsPerFrame > 0 ? asbd->mChannelsPerFrame : 1;
        BOOL nonInterleaved = (asbd->mFormatFlags & kAudioFormatFlagIsNonInterleaved) != 0 ||
                              abl->mNumberBuffers > 1;
        size_t bytesPerSample = bits / 8;
        size_t frames = 0;
        if (nonInterleaved) {
            frames = abl->mBuffers[0].mDataByteSize / bytesPerSample;
        } else {
            UInt32 chInBuf = abl->mBuffers[0].mNumberChannels > 0 ? abl->mBuffers[0].mNumberChannels : srcChannels;
            frames = abl->mBuffers[0].mDataByteSize / (bytesPerSample * chInBuf);
        }
        if (frames > 0 && frames < 4 * 1024 * 1024) {
            float *out = (float *)malloc(frames * 2 * sizeof(float));
            if (out) {
                if (nonInterleaved) {
                    for (size_t f = 0; f < frames; f++) {
                        float l = 0, r = 0;
                        for (UInt32 c = 0; c < 2; c++) {
                            UInt32 b = c < abl->mNumberBuffers ? c : 0;
                            if (!abl->mBuffers[b].mData) continue;
                            if (isFloat) {
                                const float *s = (const float *)abl->mBuffers[b].mData;
                                float v = s[f];
                                if (c == 0) l = v; else r = v;
                            } else {
                                const int16_t *s = (const int16_t *)abl->mBuffers[b].mData;
                                float v = (float)s[f] / 32768.0f;
                                if (c == 0) l = v; else r = v;
                            }
                        }
                        if (srcChannels == 1) r = l;
                        out[f * 2] = l;
                        out[f * 2 + 1] = r;
                    }
                } else {
                    UInt32 chInBuf = abl->mBuffers[0].mNumberChannels > 0 ? abl->mBuffers[0].mNumberChannels : srcChannels;
                    for (size_t f = 0; f < frames; f++) {
                        float l = 0, r = 0;
                        for (UInt32 c = 0; c < 2; c++) {
                            UInt32 sc = c < chInBuf ? c : 0;
                            if (isFloat) {
                                const float *s = (const float *)abl->mBuffers[0].mData;
                                float v = s[f * chInBuf + sc];
                                if (c == 0) l = v; else r = v;
                            } else {
                                const int16_t *s = (const int16_t *)abl->mBuffers[0].mData;
                                float v = (float)s[f * chInBuf + sc] / 32768.0f;
                                if (c == 0) l = v; else r = v;
                            }
                        }
                        if (chInBuf == 1) r = l;
                        out[f * 2] = l;
                        out[f * 2 + 1] = r;
                    }
                }
                [self pushPCM:out frames:frames];
                free(out);
            }
        }
    }
    if (block) CFRelease(block);
    free(abl);
}

- (void)stream:(SCStream *)stream didOutputSampleBuffer:(CMSampleBufferRef)sampleBuffer ofType:(SCStreamOutputType)type
{
    (void)stream;
    @autoreleasepool {
        if (@available(macOS 13.0, *)) {
            if (type != SCStreamOutputTypeAudio) return;
            pthread_mutex_lock(&_lock);
            _callbacks++;
            pthread_mutex_unlock(&_lock);
            [self handleSampleBuffer:sampleBuffer];
        }
    }
}

- (void)stream:(SCStream *)stream didStopWithError:(NSError *)error
{
    (void)stream;
    const char *msg = error ? error.localizedDescription.UTF8String : "ScreenCaptureKit stream stopped";
    [self setFailure:msg];
}

static void *YsmSystemAudioWriterThread(void *arg)
{
    YsmSystemAudioCapture *self = (__bridge YsmSystemAudioCapture *)arg;
    [self writerLoop];
    return NULL;
}

- (void)writerLoop
{
    @autoreleasepool {
        int fd = -1;
        uint8_t buf[8192];
        while (YES) {
            pthread_mutex_lock(&_lock);
            BOOL stop = _stop;
            size_t len = _len;
            pthread_mutex_unlock(&_lock);
            if (stop) break;
            if (fd < 0) {
                int tryFd = open(_fifoPath, O_WRONLY | O_NONBLOCK);
                if (tryFd < 0) {
                    if (errno == ENXIO || errno == ENOENT) {
                        struct timespec ts;
                        clock_gettime(CLOCK_REALTIME, &ts);
                        ts.tv_nsec += 5 * 1000000L;
                        if (ts.tv_nsec >= 1000000000L) { ts.tv_nsec -= 1000000000L; ts.tv_sec++; }
                        pthread_mutex_lock(&_lock);
                        if (!_stop) pthread_cond_timedwait(&_cond, &_lock, &ts);
                        pthread_mutex_unlock(&_lock);
                        continue;
                    }
                    [self setFailure:strerror(errno)];
                    usleep(5000);
                    continue;
                }
                fd = tryFd;
                continue;
            }
            if (len == 0) {
                struct timespec ts;
                clock_gettime(CLOCK_REALTIME, &ts);
                ts.tv_nsec += 50 * 1000000L;
                if (ts.tv_nsec >= 1000000000L) { ts.tv_nsec -= 1000000000L; ts.tv_sec++; }
                pthread_mutex_lock(&_lock);
                if (!_stop && _len == 0) pthread_cond_timedwait(&_cond, &_lock, &ts);
                pthread_mutex_unlock(&_lock);
                continue;
            }
            pthread_mutex_lock(&_lock);
            if (_stop) { pthread_mutex_unlock(&_lock); break; }
            size_t n = MIN(_len, sizeof(buf));
            size_t first = MIN(n, _cap - _readPos);
            memcpy(buf, _ring + _readPos, first);
            if (n > first) memcpy(buf + first, _ring, n - first);
            _readPos = (_readPos + n) % _cap;
            _len -= n;
            pthread_mutex_unlock(&_lock);

            size_t off = 0;
            while (off < n) {
                pthread_mutex_lock(&_lock);
                BOOL stopping = _stop;
                pthread_mutex_unlock(&_lock);
                if (stopping) break;
                ssize_t w = write(fd, buf + off, n - off);
                if (w > 0) {
                    off += (size_t)w;
                    pthread_mutex_lock(&_lock);
                    _bytesWritten += (uint64_t)w;
                    pthread_mutex_unlock(&_lock);
                    continue;
                }
                if (w < 0 && errno == EINTR) continue;
                if (w < 0 && (errno == EAGAIN || errno == EWOULDBLOCK)) {
                    struct pollfd pfd = { fd, POLLOUT, 0 };
                    poll(&pfd, 1, 20);
                    continue;
                }
                if (w < 0 && errno == EPIPE) {
                    close(fd);
                    fd = -1;
                    break;
                }
                close(fd);
                fd = -1;
                break;
            }
        }
        if (fd >= 0) close(fd);
        if (_fifoPath[0]) unlink(_fifoPath);
    }
}

- (BOOL)startWriter
{
    if (_writerStarted) return YES;
    pthread_mutex_lock(&_lock);
    _stop = NO;
    pthread_mutex_unlock(&_lock);
    if (pthread_create(&_writerThread, NULL, YsmSystemAudioWriterThread, (__bridge void *)self) != 0)
        return NO;
    _writerStarted = YES;
    return YES;
}

- (void)stopCaptureAndWriter
{
    if (self.stream) {
        dispatch_semaphore_t sem = dispatch_semaphore_create(0);
        [self.stream stopCaptureWithCompletionHandler:^(NSError * _Nullable error) {
            (void)error;
            dispatch_semaphore_signal(sem);
        }];
        dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 3 * NSEC_PER_SEC));
        self.stream = nil;
    }
    pthread_mutex_lock(&_lock);
    _stop = YES;
    pthread_cond_broadcast(&_cond);
    pthread_mutex_unlock(&_lock);
    if (_writerStarted) {
        pthread_join(_writerThread, NULL);
        _writerStarted = NO;
    }
    if (_fifoPath[0]) unlink(_fifoPath);
}

@end

static YsmSystemAudioCapture *gSystemAudioCapture = nil;

int32_t ysm_system_audio_start(const char *fifoPath, int32_t sampleRate, int32_t channels,
                               char *errBuf, int32_t errLen)
{
    @autoreleasepool {
        if (errBuf && errLen > 0) errBuf[0] = '\0';
        if (@available(macOS 13.0, *)) {
            if (!fifoPath) { YsmSetErr(errBuf, errLen, @"无效的音频 FIFO 路径"); return 0; }
            if (sampleRate <= 0) sampleRate = 48000;
            if (channels <= 0) channels = 2;
            if (!CGPreflightScreenCaptureAccess()) {
                YsmSetErr(errBuf, errLen, @"需要屏幕录制权限才能录制系统内录声音");
                return 0;
            }
            if (gSystemAudioCapture) {
                YsmSystemAudioCapture *old = gSystemAudioCapture;
                gSystemAudioCapture = nil;
                [old stopCaptureAndWriter];
            }
            signal(SIGPIPE, SIG_IGN);
            unlink(fifoPath);
            if (mkfifo(fifoPath, 0600) != 0) {
                YsmSetErr(errBuf, errLen, [NSString stringWithFormat:@"创建音频 FIFO 失败：%s", strerror(errno)]);
                return 0;
            }
            dispatch_semaphore_t sem = dispatch_semaphore_create(0);
            __block SCShareableContent *content = nil;
            __block NSError *lastErr = nil;
            [SCShareableContent getShareableContentWithCompletionHandler:^(SCShareableContent * _Nullable c, NSError * _Nullable error) {
                content = c; lastErr = error; dispatch_semaphore_signal(sem);
            }];
            dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 8 * NSEC_PER_SEC));
            if (!content || content.displays.count == 0) {
                unlink(fifoPath);
                YsmSetErr(errBuf, errLen, lastErr ? lastErr.localizedDescription : @"找不到可用的显示器");
                return 0;
            }
            SCDisplay *display = content.displays.firstObject;
            SCContentFilter *filter = [[SCContentFilter alloc] initWithDisplay:display excludingWindows:@[]];
            if (!filter) {
                unlink(fifoPath);
                YsmSetErr(errBuf, errLen, @"无法创建系统声音采集合成过滤器");
                return 0;
            }
            SCStreamConfiguration *config = [[SCStreamConfiguration alloc] init];
            config.width = 16;
            config.height = 16;
            config.minimumFrameInterval = CMTimeMake(1, 2);
            config.queueDepth = 8;
            config.capturesAudio = YES;
            config.sampleRate = sampleRate;
            config.channelCount = channels;
            config.excludesCurrentProcessAudio = YES;

            YsmSystemAudioCapture *cap = [[YsmSystemAudioCapture alloc] initWithFifoPath:fifoPath
                                                                            sampleRate:sampleRate channels:channels];
            if (!cap || ![cap startWriter]) {
                unlink(fifoPath);
                YsmSetErr(errBuf, errLen, @"无法初始化系统声音采集缓冲");
                return 0;
            }
            NSError *addErr = nil;
            SCStream *stream = [[SCStream alloc] initWithFilter:filter configuration:config delegate:cap];
            cap.stream = stream;
            if (![stream addStreamOutput:cap type:SCStreamOutputTypeAudio sampleHandlerQueue:cap.queue error:&addErr]) {
                [cap stopCaptureAndWriter];
                YsmSetErr(errBuf, errLen, addErr ? addErr.localizedDescription : @"无法连接系统声音采集输出");
                return 0;
            }
            dispatch_semaphore_t startSem = dispatch_semaphore_create(0);
            __block NSError *startErr = nil;
            [stream startCaptureWithCompletionHandler:^(NSError * _Nullable error) {
                startErr = error; dispatch_semaphore_signal(startSem);
            }];
            dispatch_semaphore_wait(startSem, dispatch_time(DISPATCH_TIME_NOW, 8 * NSEC_PER_SEC));
            if (startErr || [cap failed]) {
                NSString *msg = startErr ? startErr.localizedDescription : [cap failureMessage];
                [cap stopCaptureAndWriter];
                YsmSetErr(errBuf, errLen, msg);
                return 0;
            }
            gSystemAudioCapture = cap;
            gSysAudioBytesWritten = 0;
            gSysAudioFrames = 0;
            gSysAudioOverruns = 0;
            return 1;
        }
        YsmSetErr(errBuf, errLen, @"系统内录需要 macOS 13.0 或更高版本（ScreenCaptureKit 音频采集 API 自 macOS 13.0 起提供）");
        return 0;
    }
}

void ysm_system_audio_stop(void)
{
    @autoreleasepool {
        YsmSystemAudioCapture *cap = gSystemAudioCapture;
        gSystemAudioCapture = nil;
        if (!cap) return;
        gSysAudioBytesWritten = [cap bytesWritten];
        gSysAudioFrames = [cap framesCaptured];
        gSysAudioOverruns = [cap overruns];
        [cap stopCaptureAndWriter];
    }
}

double ysm_system_audio_get_bytes_written(void) { return (double)gSysAudioBytesWritten; }

#pragma mark - Audio playback (AVAudioPlayer; video-sticker preview audio)

void *ysm_audio_open(const char *utf8Path)
{
    @autoreleasepool {
        if (!utf8Path) return NULL;
        NSString *path = [NSString stringWithUTF8String:utf8Path];
        NSURL *url = path ? [NSURL fileURLWithPath:path] : nil;
        if (!url) return NULL;
        NSError *err = nil;
        AVAudioPlayer *player = [[AVAudioPlayer alloc] initWithContentsOfURL:url error:&err];
        if (!player) return NULL;
        [player prepareToPlay];
        return (__bridge_retained void *)player;
    }
}

void ysm_audio_play(void *handle)
{
    @autoreleasepool {
        AVAudioPlayer *p = (__bridge AVAudioPlayer *)handle;
        if (p) [p play];
    }
}

void ysm_audio_pause(void *handle)
{
    @autoreleasepool {
        AVAudioPlayer *p = (__bridge AVAudioPlayer *)handle;
        if (p) [p pause];
    }
}

void ysm_audio_stop(void *handle)
{
    @autoreleasepool {
        AVAudioPlayer *p = (__bridge AVAudioPlayer *)handle;
        if (p) { [p stop]; p.currentTime = 0; }
    }
}

void ysm_audio_seek(void *handle, double seconds)
{
    @autoreleasepool {
        AVAudioPlayer *p = (__bridge AVAudioPlayer *)handle;
        if (!p) return;
        double t = seconds < 0 ? 0 : seconds;
        if (t > p.duration) t = p.duration;
        p.currentTime = t;
    }
}

void ysm_audio_set_volume(void *handle, float volume)
{
    @autoreleasepool {
        AVAudioPlayer *p = (__bridge AVAudioPlayer *)handle;
        if (p) p.volume = volume < 0 ? 0 : (volume > 1 ? 1 : volume);
    }
}

double ysm_audio_clock(void *handle)
{
    @autoreleasepool {
        AVAudioPlayer *p = (__bridge AVAudioPlayer *)handle;
        return p ? p.currentTime : 0.0;
    }
}

void ysm_audio_close(void *handle)
{
    @autoreleasepool {
        if (!handle) return;
        AVAudioPlayer *p = (__bridge_transfer AVAudioPlayer *)handle;
        [p stop];
        p = nil;
    }
}


/// 启动后第一时间声明 Accessory 策略：.app 有 Info.plist 的 LSUIElement，而 dotnet run 的
/// 裸可执行没有 bundle 元数据，AppKit 默认按 Regular 启动 → Dock 出现图标、Cmd+Tab 出现条目。
/// 在 Main 里调用（早于任何窗口创建），Dock 图标从进程诞生起就不会出现。
void ysm_apply_accessory_policy_early(void)
{
    @autoreleasepool {
        // NSApp may not exist yet if Avalonia hasn't created the NSApplication instance:
        // force sharedApplication so the policy actually sticks before any window appears.
        NSApplication *app = [NSApplication sharedApplication];
        [app setActivationPolicy:NSApplicationActivationPolicyAccessory];
    }
}


#pragma mark - Input state / window geometry helpers

static int YsmKeyCodeForVK(int vk)
{
    if (vk >= 0x41 && vk <= 0x5A) {
        switch (vk) {
            case 0x41: return 0; case 0x53: return 1; case 0x44: return 2; case 0x46: return 3;
            case 0x48: return 4; case 0x47: return 5; case 0x5A: return 6; case 0x58: return 7;
            case 0x43: return 8; case 0x56: return 9; case 0x42: return 11; case 0x51: return 12;
            case 0x57: return 13; case 0x45: return 14; case 0x52: return 15; case 0x59: return 16;
            case 0x54: return 17; case 0x4F: return 31; case 0x55: return 32; case 0x49: return 34;
            case 0x50: return 35; case 0x4C: return 37; case 0x4A: return 38; case 0x4B: return 40;
            case 0x4E: return 45; case 0x4D: return 46;
            default: return -1;
        }
    }
    if (vk >= 0x30 && vk <= 0x39) {
        switch (vk) {
            case 0x31: return 18; case 0x32: return 19; case 0x33: return 20; case 0x34: return 21;
            case 0x36: return 22; case 0x35: return 23; case 0x39: return 25; case 0x37: return 26;
            case 0x38: return 28; case 0x30: return 29; default: return -1;
        }
    }
    if (vk >= 0x70 && vk <= 0x7B) {
        static const int fkeys[12] = {122,120,99,118,96,97,98,100,101,109,103,111};
        return fkeys[vk - 0x70];
    }
    switch (vk) {
        case 0x20: return 49; case 0x09: return 48; case 0x1B: return 53; case 0x08: return 51;
        case 0x2D: return 117; case 0x24: return 115; case 0x23: return 119; case 0x21: return 116;
        case 0x22: return 121; case 0x25: return 123; case 0x26: return 126; case 0x27: return 124;
        case 0x28: return 125; case 0x2C: return 105;
        case 0xBA: return 41; case 0xBB: return 24; case 0xBC: return 43; case 0xBD: return 27;
        case 0xBE: return 47; case 0xBF: return 44; case 0xC0: return 50;
        case 0xDB: return 33; case 0xDC: return 42; case 0xDD: return 30; case 0xDE: return 39;
        default: return -1;
    }
}

int32_t ysm_key_state(int32_t vk)
{
    @autoreleasepool {
        CGEventFlags flags = CGEventSourceFlagsState(kCGEventSourceStateCombinedSessionState);
        bool down = false;
        switch (vk) {
            case 0x01: down = CGEventSourceButtonState(kCGEventSourceStateCombinedSessionState, kCGMouseButtonLeft); break;
            case 0x02: down = CGEventSourceButtonState(kCGEventSourceStateCombinedSessionState, kCGMouseButtonRight); break;
            case 0x04: down = CGEventSourceButtonState(kCGEventSourceStateCombinedSessionState, kCGMouseButtonCenter); break;
            case 0x10: case 0xA0: case 0xA1: down = (flags & kCGEventFlagMaskShift) != 0; break;
            case 0x11: case 0xA2: case 0xA3: down = (flags & kCGEventFlagMaskCommand) != 0; break;   // Ctrl semantic → ⌘
            case 0x12: case 0xA4: case 0xA5: down = (flags & kCGEventFlagMaskAlternate) != 0; break;
            case 0x5B: case 0x5C: down = (flags & kCGEventFlagMaskControl) != 0; break;             // Win semantic → ⌃
            case 0x14: down = (flags & kCGEventFlagMaskAlphaShift) != 0; break;
            case 0x90: down = (flags & kCGEventFlagMaskNumericPad) != 0; break;
            default: {
                int kc = YsmKeyCodeForVK(vk);
                if (kc >= 0) down = CGEventSourceKeyState(kCGEventSourceStateCombinedSessionState, (CGKeyCode)kc);
                break;
            }
        }
        return down ? (int32_t)0x8000 : 0;
    }
}

int32_t ysm_cursor_set(double x, double y)
{
    @autoreleasepool {
        CGWarpMouseCursorPosition(CGPointMake(x, y));
        return 1;
    }
}

static NSWindow *YsmGetNSWindow(void *handle)
{
    if (!handle) return nil;
    id obj = (__bridge id)handle;
    if ([obj isKindOfClass:[NSWindow class]]) return (NSWindow *)obj;
    if ([obj isKindOfClass:[NSView class]]) return [(NSView *)obj window];
    return nil;
}

int32_t ysm_window_get_frame(void *handle, double *x, double *y, double *w, double *h)
{
    @autoreleasepool {
        NSWindow *win = YsmGetNSWindow(handle);
        if (!win) return 0;
        NSRect f = win.frame;
        CGFloat vh = YsmVirtualHeight();
        if (x) *x = f.origin.x;
        if (y) *y = vh - NSMaxY(f);
        if (w) *w = f.size.width;
        if (h) *h = f.size.height;
        return 1;
    }
}

int32_t ysm_window_set_frame(void *handle, double x, double y, double w, double h)
{
    @autoreleasepool {
        NSWindow *win = YsmGetNSWindow(handle);
        if (!win) return 0;
        NSRect cur = win.frame;
        if (w <= 0) w = cur.size.width;
        if (h <= 0) h = cur.size.height;
        CGFloat vh = YsmVirtualHeight();
        NSRect frame = NSMakeRect(x, vh - y - h, w, h);
        [win setFrame:frame display:YES];
        return 1;
    }
}

int32_t ysm_window_is_visible(void *handle)
{
    @autoreleasepool {
        NSWindow *win = YsmGetNSWindow(handle);
        return (win && win.isVisible) ? 1 : 0;
    }
}

#pragma mark - Window detection (auto-detect mode)

int32_t ysm_window_at_point(double x, double y, double *outX, double *outY, double *outW, double *outH);

// On-screen windows ordered front-to-back in global top-left-origin points. Skips our own
// overlay windows (layer >= kYsmOverlayLevel) and invisible/desktop-agent windows. Used by
// WindowDetector for the auto-detect highlight.

/// 判断是否本进程的遮挡/覆盖窗口（level >= kYsmOverlayLevel 的一律跳过，避免整屏自检）。

static BOOL YsmIsOwnOverlayWindow(NSDictionary *info)
{
    NSNumber *ownerPid = info[(id)kCGWindowOwnerPID];
    if (ownerPid == nil || ownerPid.intValue != (int)getpid()) return NO;
    NSNumber *layer = info[(id)kCGWindowLayer];
    return layer != nil && layer.intValue >= (int)kYsmOverlayLevel;
}

/// 元素级检测：用 Accessibility API 命中光标下最深的有边框 UI 元素，输出全局点矩形（top-left origin）。
/// 返回链深度（1=窗口级）；失败返回 0。需要辅助功能（Accessibility）权限。
///
/// 坐标约定（实测 macOS 15，probe20~24 取证）：
/// - AX hit-test 与 AX frame 都使用**全局 top-left 原点**坐标（与 CGWindowList 的
///   kCGWindowBounds 一致），传入/传出都不需要 bottom-left 翻转；
/// - 早期版本按 AppKit 惯例做了 `vh - y` 翻转，导致高亮框整体上下颠倒偏移
///   （表现为"差一个系统菜单栏高度"）。
///
/// 为什么不用 systemwide 命中就完事：截图遮罩是本进程的全屏窗口（level 2000），
/// AXUIElementCopyElementAtPosition(systemWide) 会直接命中自己的遮罩。所以先看
/// 命中元素是否属于本进程，是的话改用 CGWindowList 找出目标应用窗口，
/// 再用 AXUIElementCreateApplication(pid) 在那个应用内做命中测试。
int32_t ysm_element_at_point(double x, double y, double *outRects, int32_t maxRects)
{
    @autoreleasepool {
        if (maxRects <= 0 || !outRects) return 0;
        CGPoint axPoint = CGPointMake(x, y);   // AX 吃全局 top-left 坐标，直接用

        AXUIElementRef element = NULL;
        {
            AXUIElementRef system = AXUIElementCreateSystemWide();
            if (!system) return 0;
            AXUIElementRef hit = NULL;
            AXError err = AXUIElementCopyElementAtPosition(system, axPoint.x, axPoint.y, &hit);
            CFRelease(system);
            if (err != kAXErrorSuccess || !hit) return 0;
            element = hit;
        }

        // systemwide 命中可能落在本进程窗口上（截图遮罩是全屏 level-2000 窗口，
        // 点它下面的应用时 AX 第一个命中就是遮罩）。识别到这种情况时，改用
        // CGWindowList 找出该点的目标应用窗口，再在那个应用（pid）范围内重新命中。
        bool selfHit = false;
        {
            pid_t hitPid = 0;
            if (AXUIElementGetPid(element, &hitPid) == kAXErrorSuccess && hitPid == (int)getpid())
                selfHit = true;
        }
        if (selfHit) {
                CFRelease(element);
                element = NULL;
                double wx = 0, wy = 0, ww = 0, wh = 0;
                if (ysm_window_at_point(x, y, &wx, &wy, &ww, &wh) == 0) return 0;
                // ysm_window_at_point 只返回矩形，不带 pid；重新按窗口列表找 pid。
                CFArrayRef list = CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly | kCGWindowListExcludeDesktopElements, kCGNullWindowID);
                if (!list) return 0;
                pid_t targetPid = 0;
                for (NSDictionary *info in (__bridge NSArray *)list) {
                    NSNumber *ownerPid = info[(id)@"kCGWindowOwnerPID"];
                    if (ownerPid == nil || ownerPid.intValue == (int)getpid()) continue;
                    NSNumber *layer = info[(id)@"kCGWindowLayer"];
                    if (layer == nil || layer.intValue != 0) continue;
                    NSDictionary *b = info[(id)@"kCGWindowBounds"];
                    if (!b) continue;
                    double bx = [b[@"X"] doubleValue], by = [b[@"Y"] doubleValue];
                    double bw = [b[@"Width"] doubleValue], bh = [b[@"Height"] doubleValue];
                    if (x < bx || x >= bx + bw || y < by || y >= by + bh) continue;
                    targetPid = ownerPid.intValue;
                    break;
                }
                CFRelease(list);
                if (targetPid == 0) return 0;
                AXUIElementRef app = AXUIElementCreateApplication(targetPid);
                if (!app) return 0;
                AXUIElementRef hit2 = NULL;
                AXError err2 = AXUIElementCopyElementAtPosition(app, axPoint.x, axPoint.y, &hit2);
                CFRelease(app);
                if (err2 != kAXErrorSuccess || !hit2) return 0;
                element = hit2;
        }

        // 沿 AXParent 向上收集元素链（最深 → 最浅）。
        // 引用规则：CopyAttributeValue 返回 +1；chain[i] 保有自己那份引用，循环内不再额外释放。
        AXUIElementRef chain[24];
        int depth = 0;
        AXUIElementRef cur = element;   // element 持 +1
        while (cur && depth < 24) {
            chain[depth++] = cur;       // 引用移交给 chain，本层不再负责
            AXUIElementRef parent = NULL;
            if (AXUIElementCopyAttributeValue(cur, (CFStringRef)kAXParentAttribute, (CFTypeRef *)&parent) != kAXErrorSuccess || !parent) {
                cur = NULL;
                break;
            }
            cur = parent;               // 新的 +1 由下一轮移交或结尾释放
        }
        // 循环退出时 cur 是最后一个成功 Copy 出来的 parent（+1）或 NULL；只释放这一次
        if (cur) CFRelease(cur);

        // 逐个取出 frame（bottom-left origin → 转 top-left），由深到浅填 outRects。
        int32_t count = 0;
        CGFloat lastW = 0, lastH = 0;
        for (int i = 0; i < depth && count < maxRects; i++) {
            CFTypeRef val = NULL;
            if (AXUIElementCopyAttributeValue(chain[i], (CFStringRef)kAXPositionAttribute, &val) == kAXErrorSuccess && val) {
                CGPoint p = {0, 0};
                if (CFGetTypeID(val) == AXValueGetTypeID() &&
                    AXValueGetValue((AXValueRef)val, kAXValueCGPointType, &p)) {
                    CFRelease(val);
                    val = NULL;
                    if (AXUIElementCopyAttributeValue(chain[i], (CFStringRef)kAXSizeAttribute, &val) == kAXErrorSuccess && val &&
                        CFGetTypeID(val) == AXValueGetTypeID()) {
                        CGSize s = {0, 0};
                        if (AXValueGetValue((AXValueRef)val, kAXValueCGSizeType, &s)) {
                            // 过滤与已收录矩形完全同框的容器（避免整条链都是同一个矩形）
                            if (s.width > 1 && s.height > 1 && (s.width != lastW || s.height != lastH)) {
                                // AX frame 已是全局 top-left 原点坐标，直接透传
                                outRects[count * 4 + 0] = p.x;
                                outRects[count * 4 + 1] = p.y;
                                outRects[count * 4 + 2] = s.width;
                                outRects[count * 4 + 3] = s.height;
                                lastW = s.width; lastH = s.height;
                                count++;
                            }
                        }
                    }
                }
            }
            if (val) CFRelease(val);
            CFRelease(chain[i]);
        }
        return count;
    }
}

/// 枚举光标点处的"最前面的正常应用窗口"，输出全局点坐标（top-left origin）。
/// 按 CGWindowList 的 Z 序（从前往后）扫描。注意：Dock 拥有一个覆盖全屏的 layer-20 窗口、
/// 访达桌面/Window Server 是负层、菜单栏是 layer-24，都会排在普通窗口前面——普通应用窗口
/// 恒为 layer 0，因此只接受 layer 0，并跳过本进程自己的窗口（遮罩/托盘弹层）。
int32_t ysm_window_at_point(double x, double y, double *outX, double *outY, double *outW, double *outH)
{
    @autoreleasepool {
        CFArrayRef list = CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly | kCGWindowListExcludeDesktopElements, kCGNullWindowID);
        if (!list) return 0;
        // kCGWindowName/kCGWindowBounds 等 CFString 键在头文件中随 SDK 版本条件暴露，
        // 这里直接用字面量（值与 CGWindow.h 声明一致）。
        NSString *kBounds = @"kCGWindowBounds";
        NSString *kOwnerPid = @"kCGWindowOwnerPID";
        NSString *kLayer = @"kCGWindowLayer";
        NSString *kAlpha = @"kCGWindowAlpha";
        int32_t found = 0;
        for (NSDictionary *info in (__bridge NSArray *)list) {
            NSNumber *ownerPid = info[kOwnerPid];
            BOOL own = ownerPid != nil && ownerPid.intValue == (int)getpid();
            NSNumber *layer = info[kLayer];
            // 自家窗口只跳过非 0 层（截图遮罩 2000 / 抬升弹层 2001 / 托盘弹窗）；
            // layer 0 的自家普通窗口（设置、贴图等）保留，可被检测高亮。
            if (own && layer != nil && layer.intValue != 0) continue;
            if (!own && (layer == nil || layer.intValue != 0)) continue;          // Dock/桌面/菜单栏等系统层
            NSDictionary *bounds = info[kBounds];
            if (!bounds || bounds[@"Width"] == nil) continue;
            double wx = [bounds[@"X"] doubleValue];
            double wy = [bounds[@"Y"] doubleValue];
            double ww = [bounds[@"Width"] doubleValue];
            double wh = [bounds[@"Height"] doubleValue];
            if (ww < 40 || wh < 40) continue;                 // 忽略极小的悬浮件（状态条气泡等）
            if (x < wx || x >= wx + ww || y < wy || y >= wy + wh) continue;
            NSNumber *alpha = info[kAlpha];
            if (alpha != nil && alpha.doubleValue < 0.05) continue;
            if (outX) *outX = wx;
            if (outY) *outY = wy;
            if (outW) *outW = ww;
            if (outH) *outH = wh;
            found = 1;
            break;
        }
        CFRelease(list);
        return found;
    }
}

#pragma mark - Window helpers (NSWindow handles)

void ysm_show_message(const char *title, const char *text)
{
    @autoreleasepool {
        // Accessory (LSUIElement) apps do not automatically activate when showing a modal alert;
        // a hidden runModal blocks the UI and makes the app look frozen/unquittable.
        [NSApp activateIgnoringOtherApps:YES];
        NSAlert *alert = [[NSAlert alloc] init];
        alert.messageText = [NSString stringWithUTF8String:(title ?: "")];
        alert.informativeText = [NSString stringWithUTF8String:(text ?: "")];
        [alert addButtonWithTitle:@"OK"];
        alert.window.level = NSFloatingWindowLevel;
        [alert.window center];
        [alert.window makeKeyAndOrderFront:nil];
        [alert runModal];
    }
}

const char *ysm_frontmost_app_name(void)
{
    @autoreleasepool {
        NSRunningApplication *app = [[NSWorkspace sharedWorkspace] frontmostApplication];
        return app ? strdup(app.localizedName.UTF8String ?: "") : strdup("");
    }
}


void ysm_window_set_cloaked(void *handle, int32_t cloaked)
{
    @autoreleasepool {
        NSWindow *win = YsmGetNSWindow(handle);
        if (!win) return;
        [win setAlphaValue:(cloaked ? 0.0 : 1.0)];
    }
}

#pragma mark - Full-screen overlay presentation
static NSTimer *g_popupGuardTimer = nil;
static NSHashTable *g_raisedPopupWindows = nil;

static void YsmStartPopupGuardIfNeeded(void)
{
    if (g_popupGuardTimer) return;
    g_raisedPopupWindows = [NSHashTable weakObjectsHashTable];
    g_popupGuardTimer = [NSTimer scheduledTimerWithTimeInterval:0.02 repeats:YES block:^(NSTimer *timer) {
        BOOL hasTopmost = NO;
        for (NSWindow *w in [NSApp windows]) {
            if (w && w.isVisible && w.level >= kYsmOverlayLevel) { hasTopmost = YES; break; }
        }
        if (hasTopmost) {
            for (NSWindow *w in [NSApp windows]) {
                if (w && w.isVisible && w.level == (NSWindowLevel)101) {
                    [w setLevel:kYsmRaisedPopupLevel];
                    [g_raisedPopupWindows addObject:w];
                }
            }
        } else {
            for (NSWindow *w in g_raisedPopupWindows.allObjects) {
                if (w && w.level == kYsmRaisedPopupLevel) [w setLevel:(NSWindowLevel)101];
            }
            [g_raisedPopupWindows removeAllObjects];
        }
    }];
}

// Force a borderless transparent overlay frame to the exact virtual-screen point rect,
// bypassing AppKit's automatic constraint below the menu bar. Does not activate or raise.
void ysm_window_set_overlay_frame(void *nsWindow, double x, double y, double w, double h)
{
    @autoreleasepool {
        NSWindow *win = YsmGetNSWindow(nsWindow);
        if (!win) return;
        CGFloat virtualH = YsmVirtualHeight();
        NSRect frame = NSMakeRect(x, virtualH - y - h, w, h);
        // Do not touch styleMask here: changing it on an already-visible Avalonia window makes
        // AppKit/Avalonia reassert window flags (including ignoresMouseEvents) asynchronously.
        NSWindowCollectionBehavior behavior = [win collectionBehavior];
        behavior |= NSWindowCollectionBehaviorCanJoinAllSpaces
                 | NSWindowCollectionBehaviorFullScreenAuxiliary
                 | NSWindowCollectionBehaviorStationary
                 | NSWindowCollectionBehaviorIgnoresCycle;
        [win setCollectionBehavior:behavior];
        [win setHasShadow:NO];
        [win setOpaque:NO];
        [win setBackgroundColor:[NSColor clearColor]];
        [win setFrame:frame display:YES];
    }
}

void ysm_overlay_present(void *nsWindow, double x, double y, double w, double h)
{
    @autoreleasepool {
        NSWindow *win = YsmGetNSWindow(nsWindow);
        if (!win) return;
        YsmStartPopupGuardIfNeeded();
        CGFloat virtualH = YsmVirtualHeight();
        // Convert top-left global points to AppKit bottom-left screen coordinates.
        NSRect frame = NSMakeRect(x, virtualH - y - h, w, h);
        // Keep the previously active app active/focused: the overlay must not activate yuSnip
        // or steal key window (otherwise the foreground window's traffic lights flash gray).
        if ([win respondsToSelector:@selector(_setPreventsActivation:)]) [win _setPreventsActivation:YES];
        if ([win respondsToSelector:@selector(_setAvoidsActivation:)]) [win _setAvoidsActivation:YES];
        [win setStyleMask:NSWindowStyleMaskBorderless];
        [win setLevel:kYsmOverlayLevel];
        NSWindowCollectionBehavior behavior = [win collectionBehavior];
        behavior |= NSWindowCollectionBehaviorCanJoinAllSpaces
                 | NSWindowCollectionBehaviorFullScreenAuxiliary
                 | NSWindowCollectionBehaviorStationary
                 | NSWindowCollectionBehaviorIgnoresCycle;
        [win setCollectionBehavior:behavior];
        [win setHasShadow:NO];
        [win setOpaque:NO];
        [win setBackgroundColor:[NSColor clearColor]];
        [win setIgnoresMouseEvents:NO];
        [win setFrame:frame display:YES];
        [NSApp setActivationPolicy:NSApplicationActivationPolicyAccessory];
        g_overlayWindow = win;
        [win orderFrontRegardless];
    }
}

// 文字编辑（含系统输入法）要求遮挡层短暂成为应用的 key window：非激活遮罩收不到
// IME 的上屏/候选窗定位。进入编辑时临时激活并把遮罩设为 key，退出时还原并切回原前台应用。
static void YsmSetWindowCanBecomeKey(NSWindow *win, BOOL value)
{
    if (!win) return;
    SEL sel = NSSelectorFromString(@"setCanBecomeKeyWindow:");
    if ([win respondsToSelector:sel]) {
        void (*fn)(id, SEL, BOOL) = (void (*)(id, SEL, BOOL))objc_msgSend;
        fn(win, sel, value);
    }
}

void ysm_overlay_begin_text_input(void *nsWindow)
{
    @autoreleasepool {
        NSWindow *win = YsmGetNSWindow(nsWindow);
        if (!win) return;
        if (g_textInputOverlay == win) return;
        if (g_textInputOverlay != nil) return;
        pid_t selfPid = [[NSProcessInfo processInfo] processIdentifier];
        BOOL wasActive = [NSApp isActive];
        NSRunningApplication *front = [[NSWorkspace sharedWorkspace] frontmostApplication];
        g_textInputPreviousApp = (!wasActive && front && front.processIdentifier != selfPid) ? front : nil;
        g_textInputOverlay = win;
        g_textInputPreviousCanBecomeKey = [win canBecomeKeyWindow];
        YsmSetWindowCanBecomeKey(win, YES);
        if ([win respondsToSelector:@selector(_setPreventsActivation:)]) [win _setPreventsActivation:NO];
        if ([win respondsToSelector:@selector(_setAvoidsActivation:)]) [win _setAvoidsActivation:NO];
        [NSApp setActivationPolicy:NSApplicationActivationPolicyAccessory];
        [NSApp activateIgnoringOtherApps:YES];
        [win makeKeyAndOrderFront:nil];
    }
}

void ysm_overlay_end_text_input(void *nsWindow)
{
    @autoreleasepool {
        NSWindow *win = g_textInputOverlay;
        if (!win) return;
        if (nsWindow) {
            NSWindow *arg = YsmGetNSWindow(nsWindow);
            if (arg && arg != win) return;
        }
        g_textInputOverlay = nil;
        YsmSetWindowCanBecomeKey(win, g_textInputPreviousCanBecomeKey);
        if ([win respondsToSelector:@selector(_setPreventsActivation:)]) [win _setPreventsActivation:YES];
        if ([win respondsToSelector:@selector(_setAvoidsActivation:)]) [win _setAvoidsActivation:YES];
        NSRunningApplication *prev = g_textInputPreviousApp;
        g_textInputPreviousApp = nil;
        BOOL stillOurs = [NSApp isActive];
        if (prev && !prev.terminated && stillOurs)
            [prev activateWithOptions:NSApplicationActivateIgnoringOtherApps];
    }
}

void ysm_screen_safe_insets(double *top, double *left, double *bottom, double *right)
{
    @autoreleasepool {
        NSEdgeInsets in = NSEdgeInsetsMake(0, 0, 0, 0);
        NSScreen *screen = [NSScreen mainScreen];
        if (!screen) screen = [NSScreen screens].firstObject;
        if (screen) {
            if (@available(macOS 12.0, *)) in = screen.safeAreaInsets;
        }
        if (top) *top = in.top;
        if (left) *left = in.left;
        if (bottom) *bottom = in.bottom;
        if (right) *right = in.right;
    }
}

#pragma mark - Scroll monitor (long-scroll direction hints) and wheel injection

typedef void (*YsmScrollCallback)(int32_t dx, int32_t dy, int32_t shiftDown);
static YsmScrollCallback g_scrollCallback = NULL;
static CFMachPortRef g_scrollTap = NULL;

static CGEventRef YsmScrollTapCallback(CGEventTapProxy proxy, CGEventType type, CGEventRef event, void *userData)
{
    if (type == kCGEventTapDisabledByTimeout || type == kCGEventTapDisabledByUserInput) {
        if (g_scrollTap) CGEventTapEnable(g_scrollTap, true);
        return event;
    }
    if (type != kCGEventScrollWheel) return event;
    YsmScrollCallback cb = g_scrollCallback;
    if (!cb) return event;
    // Trackpads deliver precise pixel deltas in PointDelta (and Stage 2 momentum); discrete
    // wheels only fill DeltaAxis. Read both so direction hints work for trackpad scrolling too.
    int32_t dy = (int32_t)CGEventGetIntegerValueField(event, kCGScrollWheelEventPointDeltaAxis1);
    int32_t dx = (int32_t)CGEventGetIntegerValueField(event, kCGScrollWheelEventPointDeltaAxis2);
    if (dy == 0 && dx == 0) {
        dy = (int32_t)CGEventGetIntegerValueField(event, kCGScrollWheelEventDeltaAxis1);
        dx = (int32_t)CGEventGetIntegerValueField(event, kCGScrollWheelEventDeltaAxis2);
    }
    int32_t shift = (CGEventGetFlags(event) & kCGEventFlagMaskShift) ? 1 : 0;
    if (dy != 0 || dx != 0) cb(dx, dy, shift);
    return event;
}

int32_t ysm_scroll_monitor_start(YsmScrollCallback cb)
{
    g_scrollCallback = cb;
    if (g_scrollTap) return 1;
    CGEventMask mask = CGEventMaskBit(kCGEventScrollWheel);
    g_scrollTap = CGEventTapCreate(kCGHIDEventTap, kCGHeadInsertEventTap, kCGEventTapOptionListenOnly,
                                   mask, &YsmScrollTapCallback, NULL);
    if (!g_scrollTap) return 0;
    CFRunLoopSourceRef src = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, g_scrollTap, 0);
    if (!src) { CFRelease(g_scrollTap); g_scrollTap = NULL; return 0; }
    CFRunLoopAddSource(CFRunLoopGetMain(), src, kCFRunLoopDefaultMode);
    CFRelease(src);
    CGEventTapEnable(g_scrollTap, true);
    return 1;
}

void ysm_scroll_monitor_stop(void)
{
    if (g_scrollTap) {
        CGEventTapEnable(g_scrollTap, false);
        CFMachPortInvalidate(g_scrollTap);
        CFRelease(g_scrollTap);
        g_scrollTap = NULL;
    }
    g_scrollCallback = NULL;
}

// Post a synthetic scroll wheel event at the current cursor. delta uses Windows wheel units
// (120 = one notch); convert to macOS line units.
// Returns 1 = posted, 0 = event creation failed, -1 = the process lacks Accessibility trust
// (CGEventPost is silently dropped without it; listen-only event taps only need Input Monitoring).
int32_t ysm_post_scroll_wheel(int32_t horizontal, int32_t delta)
{
    @autoreleasepool {
        if (@available(macOS 10.15, *)) {
            if (!CGPreflightPostEventAccess()) return -1;
        }
        CGEventRef cur = CGEventCreate(NULL);
        CGPoint p = cur ? CGEventGetLocation(cur) : CGPointZero;
        if (cur) CFRelease(cur);
        int32_t units = delta / 10;
        if (units == 0) units = delta > 0 ? 1 : -1;
        int32_t v = horizontal ? 0 : units;
        int32_t h = horizontal ? units : 0;
        CGEventRef ev = CGEventCreateScrollWheelEvent(NULL, kCGScrollEventUnitLine, 2, v, h);
        if (!ev) return 0;
        CGEventSetLocation(ev, p);
        CGEventPost(kCGHIDEventTap, ev);
        CFRelease(ev);
        return 1;
    }
}

#pragma mark - SendInput（动作模块的键盘 / 鼠标注入，Win32 语义）

// Windows 虚拟键码 → macOS 键盘虚拟键码（kVK_*，按 ANSI US 布局取键位）。
// 修饰键口径与 HotKeyManager 的注册映射一致：Windows 的 Ctrl 落到 ⌘、Win 落到 ⌃、Alt 落到 ⌥，
// 这样动作里的 Ctrl+C / V / A / Z… 在 macOS 上就是系统约定的 ⌘ 快捷键。无法映射返回 -1。
static int32_t YsmWinVkToMacKeyCode(uint32_t vk)
{
    if (vk >= 0x41 && vk <= 0x5A) {                       // A–Z
        static const int8_t letters[26] = { 0x00,0x0B,0x08,0x02,0x0E,0x03,0x05,0x04,0x22,0x26,0x28,0x25,0x2E,0x2D,
                                             0x1F,0x23,0x0C,0x0F,0x01,0x11,0x20,0x09,0x0D,0x07,0x10,0x06 };
        return letters[vk - 0x41];
    }
    if (vk >= 0x30 && vk <= 0x39) {                       // 0–9
        static const int8_t digits[10] = { 0x1D,0x12,0x13,0x14,0x15,0x17,0x16,0x1A,0x1C,0x19 };
        return digits[vk - 0x30];
    }
    if (vk >= 0x60 && vk <= 0x69) {                       // NumPad0–9
        static const int8_t numpad[10] = { 0x52,0x53,0x54,0x55,0x56,0x57,0x58,0x59,0x5B,0x5C };
        return numpad[vk - 0x60];
    }
    if (vk >= 0x70 && vk <= 0x7B) {                       // F1–F12
        static const int8_t fkeys[12] = { 0x7A,0x78,0x63,0x76,0x60,0x61,0x62,0x64,0x65,0x6D,0x67,0x6F };
        return fkeys[vk - 0x70];
    }
    switch (vk) {
        case 0x08: return 0x33;   // BACK
        case 0x09: return 0x30;   // TAB
        case 0x0D: return 0x24;   // RETURN
        case 0x10: case 0xA0: return 0x38;    // Shift（左）
        case 0xA1: return 0x3C;               // 右 Shift
        case 0x11: case 0xA2: return 0x37;    // Ctrl → ⌘（左）
        case 0xA3: return 0x36;               // 右 Ctrl → 右 ⌘
        case 0x12: case 0xA4: return 0x3A;    // Alt → ⌥（左）
        case 0xA5: return 0x3D;               // 右 Alt → 右 ⌥
        case 0x5B: return 0x3B;               // 左 Win → ⌃
        case 0x5C: return 0x3E;               // 右 Win → 右 ⌃
        case 0x14: return 0x39;   // CAPSLOCK
        case 0x1B: return 0x35;   // ESCAPE
        case 0x20: return 0x31;   // SPACE
        case 0x21: return 0x74;   // PRIOR
        case 0x22: return 0x79;   // NEXT
        case 0x23: return 0x77;   // END
        case 0x24: return 0x73;   // HOME
        case 0x25: return 0x7B;   // LEFT
        case 0x26: return 0x7E;   // UP
        case 0x27: return 0x7C;   // RIGHT
        case 0x28: return 0x7D;   // DOWN
        case 0x2D: return 0x72;   // INSERT → Help/Insert
        case 0x2E: return 0x75;   // DELETE → Forward Delete
        case 0x90: return 0x47;   // NUMLOCK → 小键盘 Clear
        case 0x6A: return 0x43;   // MULTIPLY
        case 0x6B: return 0x45;   // ADD
        case 0x6D: return 0x4E;   // SUBTRACT
        case 0x6E: return 0x41;   // DECIMAL
        case 0x6F: return 0x4B;   // DIVIDE
        case 0xBA: return 0x29;   // OEM_1 ;:
        case 0xBB: return 0x18;   // OEM_PLUS =+
        case 0xBC: return 0x2B;   // OEM_COMMA
        case 0xBD: return 0x1B;   // OEM_MINUS
        case 0xBE: return 0x2F;   // OEM_PERIOD
        case 0xBF: return 0x2C;   // OEM_2 /?
        case 0xC0: return 0x32;   // OEM_3 `~
        case 0xDB: return 0x21;   // OEM_4 [{
        case 0xDC: return 0x2A;   // OEM_5 \|
        case 0xDD: return 0x1E;   // OEM_6 ]}
        case 0xDE: return 0x27;   // OEM_7 '"
        default: return -1;
    }
}

uint32_t ysm_map_vk(uint32_t vk)
{
    int32_t code = YsmWinVkToMacKeyCode(vk);
    return code < 0 ? 0u : (uint32_t)code;
}

// 单条 INPUT：type 1 = 键盘（keyFlags 为 Win32 KEYEVENTF_*：0x2 松开、0x4 Unicode，此时 scan 是 UTF-16 码元），
// type 0 = 鼠标（mouseFlags 为 MOUSEEVENTF_* 位：MOVE/LEFTDOWN/LEFTUP/RIGHTDOWN/RIGHTUP/MIDDLEDOWN/MIDDLEUP/WHEEL/ABSOLUTE）。
// 返回 1 已投递 / 0 无法映射或创建失败 / -1 缺少「辅助功能」权限（CGEventPost 会被静默丢弃）。
int32_t ysm_post_input(int32_t type, uint32_t vk, uint32_t scan, uint32_t keyFlags,
                       int32_t dx, int32_t dy, int32_t mouseData, uint32_t mouseFlags)
{
    @autoreleasepool {
        if (@available(macOS 10.15, *)) {
            if (!CGPreflightPostEventAccess()) return -1;
        }
        if (type == 1) {
            bool down = (keyFlags & 0x0002) == 0;
            CGKeyCode code = 0;
            UniChar text[2] = {0};
            UniCharCount textLen = 0;
            if (keyFlags & 0x0004) {
                text[textLen++] = (UniChar)(scan & 0xFFFF);
            } else {
                int32_t mapped = YsmWinVkToMacKeyCode(vk);
                if (mapped < 0) return 0;
                code = (CGKeyCode)mapped;
            }
            CGEventRef ev = CGEventCreateKeyboardEvent(NULL, code, down);
            if (!ev) return 0;
            if (textLen) CGEventKeyboardSetUnicodeString(ev, textLen, text);
            CGEventPost(kCGHIDEventTap, ev);
            CFRelease(ev);
            return 1;
        }
        if (type == 0) {
            CGEventRef cur = CGEventCreate(NULL);
            CGPoint p = cur ? CGEventGetLocation(cur) : CGPointZero;     // 全局坐标，单位是逻辑点
            if (cur) CFRelease(cur);
            NSScreen *main = [NSScreen mainScreen];
            CGFloat scale = main.backingScaleFactor > 0 ? main.backingScaleFactor : 1.0;
            if (mouseFlags & 0x8000) {                                    // ABSOLUTE：0..65535 归一化到整屏
                NSRect vf = [main convertRectToBacking:main.frame];
                p = CGPointMake(main.frame.origin.x + vf.size.width * (dx / 65535.0) / scale,
                                main.frame.origin.y + vf.size.height * (dy / 65535.0) / scale);
            } else if (mouseFlags & 0x0001) {                             // MOVE：相对位移，像素 → 点
                p = CGPointMake(p.x + dx / scale, p.y + dy / scale);
            }
            CGEventType et = 0;
            CGMouseButton button = kCGMouseButtonLeft;
            if (mouseFlags & 0x0002) et = kCGEventLeftMouseDown;
            else if (mouseFlags & 0x0004) et = kCGEventLeftMouseUp;
            else if (mouseFlags & 0x0008) { et = kCGEventRightMouseDown; button = kCGMouseButtonRight; }
            else if (mouseFlags & 0x0010) { et = kCGEventRightMouseUp; button = kCGMouseButtonRight; }
            else if (mouseFlags & 0x0020) { et = kCGEventOtherMouseDown; button = kCGMouseButtonCenter; }
            else if (mouseFlags & 0x0040) { et = kCGEventOtherMouseUp; button = kCGMouseButtonCenter; }
            else if (mouseFlags & 0x0001) et = kCGEventMouseMoved;
            else if (mouseFlags & 0x0800) {                               // WHEEL：120 = 一格 → 行单位
                int32_t units = mouseData / 10;
                if (units == 0) units = mouseData > 0 ? 1 : -1;
                CGEventRef ev = CGEventCreateScrollWheelEvent(NULL, kCGScrollEventUnitLine, 1, units);
                if (!ev) return 0;
                CGEventSetLocation(ev, p);
                CGEventPost(kCGHIDEventTap, ev);
                CFRelease(ev);
                return 1;
            } else if (mouseFlags & 0x01000) {                            // HWHEEL
                int32_t units = mouseData / 10;
                if (units == 0) units = mouseData > 0 ? 1 : -1;
                CGEventRef ev = CGEventCreateScrollWheelEvent(NULL, kCGScrollEventUnitLine, 2, 0, units);
                if (!ev) return 0;
                CGEventSetLocation(ev, p);
                CGEventPost(kCGHIDEventTap, ev);
                CFRelease(ev);
                return 1;
            } else return 0;
            CGEventRef ev = CGEventCreateMouseEvent(NULL, et, p, button);
            if (!ev) return 0;
            CGEventSetIntegerValueField(ev, kCGMouseEventClickState, 1);
            CGEventPost(kCGHIDEventTap, ev);
            CFRelease(ev);
            return 1;
        }
        return 0;
    }
}

#pragma mark - Native status bar item (Windows-style custom menu trigger)

typedef void (*YsmStatusCallback)(int32_t button);
static YsmStatusCallback g_statusCallback = NULL;
static NSStatusItem *g_statusItem = nil;
static id g_statusTarget = nil;

@interface YsmStatusTarget : NSObject
- (void)onStatusItemClick:(id)sender;
@end
@implementation YsmStatusTarget
- (void)onStatusItemClick:(id)sender
{
    (void)sender;
    int32_t button = 1;
    NSEvent *ev = [NSApp currentEvent];
    if (ev) {
        if (ev.type == NSEventTypeRightMouseUp || ev.type == NSEventTypeRightMouseDown) button = 2;
        else if ((ev.modifierFlags & NSEventModifierFlagControl) != 0) button = 2;
    }
    if (g_statusCallback) g_statusCallback(button);
}
@end

int32_t ysm_status_item_create(YsmStatusCallback cb, const char *iconPath)
{
    @autoreleasepool {
        // 托盘应用不占 Dock：.app 里由 Info.plist 的 LSUIElement 负责，dotnet run 的裸可执行
        // 没有 bundle metadata，在这里补上（与 ysm_activate_app 使用的策略一致）。
        [NSApp setActivationPolicy:NSApplicationActivationPolicyAccessory];
        g_statusCallback = cb;
        if (!g_statusTarget) g_statusTarget = [[YsmStatusTarget alloc] init];
        if (!g_statusItem) {
            g_statusItem = [[NSStatusBar systemStatusBar] statusItemWithLength:NSSquareStatusItemLength];
        }
        NSStatusItem *item = g_statusItem;
        NSButton *button = item.button;
        button.target = g_statusTarget;
        button.action = @selector(onStatusItemClick:);
        [button sendActionOn:(NSEventMaskLeftMouseUp | NSEventMaskRightMouseUp)];
        button.image = nil;
        if (iconPath) {
            NSString *path = [NSString stringWithUTF8String:iconPath];
            NSImage *img = [[NSImage alloc] initWithContentsOfFile:path];
            if (img) {
                img.size = NSMakeSize(18, 18);
                button.image = img;
                button.imagePosition = NSImageOnly;
            }
        }
        if (!button.image) button.title = @"yuSnip";
        button.toolTip = @"yuSnip";
        return 1;
    }
}

int32_t ysm_status_item_get_rect(double *x, double *y, double *w, double *h)
{
    @autoreleasepool {
        if (!g_statusItem || !g_statusItem.button || !g_statusItem.button.window) return 0;
        NSRect screenRect = g_statusItem.button.window.frame;
        NSRect flipped = YsmFlip(screenRect);
        if (x) *x = flipped.origin.x;
        if (y) *y = flipped.origin.y;
        if (w) *w = flipped.size.width;
        if (h) *h = flipped.size.height;
        return 1;
    }
}
