//
//  IDProtocol.m
//

#import "IDProtocol.h"
#import "IDSettings.h"
#import <UIKit/UIKit.h>
#import <sys/sysctl.h>

static NSString *IDSysctlString(const char *name) {
    size_t size = 0;
    if (sysctlbyname(name, NULL, &size, NULL, 0) != 0 || size == 0) return nil;
    char *buf = (char *)malloc(size + 1);
    if (!buf) return nil;
    memset(buf, 0, size + 1);
    NSString *result = nil;
    if (sysctlbyname(name, buf, &size, NULL, 0) == 0)
        result = [NSString stringWithUTF8String:buf];
    free(buf);
    return result;
}

static int64_t IDSysctlInt(const char *name) {
    int64_t value = 0;
    size_t size = sizeof(value);
    if (sysctlbyname(name, &value, &size, NULL, 0) != 0) return 0;
    return value;
}

uint32_t IDReadLE32(const uint8_t *p) {
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

int64_t IDReadLE64(const uint8_t *p) {
    uint64_t lo = 0, hi = 0;
    for (int i = 0; i < 4; i++) lo |= ((uint64_t)p[i]) << (8 * i);
    for (int i = 0; i < 4; i++) hi |= ((uint64_t)p[4 + i]) << (8 * i);
    return (int64_t)(lo | (hi << 32));
}

BOOL IDParseFrameHeader(const uint8_t *buf, NSUInteger len, IDFrameHeader *header) {
    if (!buf || len < ID_FRAME_HEADER_SIZE || !header) return NO;
    header->magic     = IDReadLE32(buf);
    header->version   = buf[4];
    header->type      = buf[5];
    header->flags     = buf[6];
    header->reserved  = buf[7];
    header->timestamp = IDReadLE64(buf + 8);
    header->frameId   = IDReadLE32(buf + 16);
    header->payloadLen= IDReadLE32(buf + 20);
    return header->magic == ID_MAGIC && header->version == ID_PROTOCOL_VERSION;
}

static void IDAppendLE32(NSMutableData *d, uint32_t v) {
    uint8_t b[4] = { (uint8_t)v, (uint8_t)(v >> 8), (uint8_t)(v >> 16), (uint8_t)(v >> 24) };
    [d appendBytes:b length:4];
}
static void IDAppendLE64(NSMutableData *d, int64_t v) {
    uint64_t u = (uint64_t)v;
    uint8_t b[8];
    for (int i = 0; i < 8; i++) b[i] = (uint8_t)(u >> (8 * i));
    [d appendBytes:b length:8];
}

@implementation IDProtocol

+ (NSData *)helloWithDeviceName:(NSString *)name os:(NSString *)os screenW:(NSInteger)w screenH:(NSInteger)h {
    return [self helloWithDeviceName:name os:os screenW:w screenH:h transport:@"wireless"];
}

+ (NSData *)helloWithDeviceName:(NSString *)name
                             os:(NSString *)os
                        screenW:(NSInteger)w
                        screenH:(NSInteger)h
                      transport:(NSString *)transport {
    IDSettings *s = [IDSettings shared];
    return [self helloWithDeviceName:name os:os screenW:w screenH:h
                          transport:transport quality:s.quality fps:s.fps];
}

+ (NSData *)helloWithDeviceName:(NSString *)name
                             os:(NSString *)os
                        screenW:(NSInteger)w
                        screenH:(NSInteger)h
                      transport:(NSString *)transport
                        quality:(NSInteger)quality
                            fps:(NSInteger)fps {
    NSString *model = IDSysctlString("hw.model");
    if (model.length == 0) model = [UIDevice currentDevice].model;
    int cores = (int)IDSysctlInt("hw.ncpu");
    int64_t mem = IDSysctlInt("hw.memsize");
    NSMutableDictionary *d = [NSMutableDictionary dictionaryWithDictionary:@{
        @"cmd": @"hello",
        @"device": name ?: @"iPad",
        @"os": os ?: @"",
        @"model": model ?: @"",
        @"cores": @(cores),
        @"mem": @(mem),
        @"screenW": @(w),
        @"screenH": @(h),
        @"codecs": @[ @"h264", @"mjpeg" ],
        @"audio": @YES,   // 声明支持声音投屏（16kHz/单声道/16bit PCM）
        @"transport": transport.length ? transport : @"wireless",
        @"quality": @(quality),
        @"fps": @(fps),
        @"token": @""
    }];
    return [self frameWithControl:d frameId:0];
}

+ (NSDictionary *)parseControl:(NSData *)data {
    if (!data || data.length == 0) return nil;
    NSError *err = nil;
    id obj = [NSJSONSerialization JSONObjectWithData:data options:0 error:&err];
    if (err || ![obj isKindOfClass:[NSDictionary class]]) return nil;
    return (NSDictionary *)obj;
}

+ (NSData *)frameWithControl:(NSDictionary *)dict frameId:(uint32_t)fid {
    NSData *json = [NSJSONSerialization dataWithJSONObject:dict options:0 error:nil];
    NSMutableData *frame = [NSMutableData dataWithCapacity:ID_FRAME_HEADER_SIZE + json.length];
    IDAppendLE32(frame, ID_MAGIC);
    uint8_t hdr[4] = { ID_PROTOCOL_VERSION, IDFrameTypeControl, 0, 0 };
    [frame appendBytes:hdr length:4];
    IDAppendLE64(frame, [self nowMs]);
    IDAppendLE32(frame, fid);
    IDAppendLE32(frame, (uint32_t)json.length);
    [frame appendData:json];
    return frame;
}

+ (int64_t)nowMs {
    return (int64_t)([[NSDate date] timeIntervalSince1970] * 1000.0);
}

@end
