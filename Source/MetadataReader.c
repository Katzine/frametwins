// Private worker protocol. Load the FFmpeg DLLs only from the selected FFprobe installation.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdio.h>
#include <stdint.h>
#include <stdarg.h>
#include <string.h>
#include <wchar.h>
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/log.h>

#define WIDE_(x) L##x
#define WIDE(x) WIDE_(x)
#define STRING_(x) #x
#define STRING(x) STRING_(x)
#define DLL(name,major) L##name L"-" WIDE(STRING(major)) L".dll"

static unsigned (*format_version)(void), (*codec_version)(void), (*util_version)(void);
static int (*open_input)(AVFormatContext **, const char *, const AVInputFormat *, AVDictionary **);
static void (*close_input)(AVFormatContext **);
static int (*find_stream_info)(AVFormatContext *, AVDictionary **);
static int (*match_stream)(AVFormatContext *, AVStream *, const char *);
static const AVCodecDescriptor *(*descriptor)(enum AVCodecID);
static int (*dict_set)(AVDictionary **, const char *, const char *, int);
static void (*dict_free)(AVDictionary **);
static void (*log_callback)(void (*)(void *, int, const char *, va_list));
static volatile LONG warned;

static void log_message(void *context, int level, const char *message, va_list args)
{
    if (level <= AV_LOG_WARNING) InterlockedExchange(&warned, 1);
}

static HMODULE load_from(const wchar_t *dir, const wchar_t *name)
{
    wchar_t path[32768];
    if (swprintf_s(path, _countof(path), L"%s\\%s", dir, name) < 0) return NULL;
    return LoadLibraryExW(path, NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
}

#define BIND(dll, fn, symbol) if (!(*(FARPROC *)&fn = GetProcAddress(dll, symbol))) return 0
static int initialize(const wchar_t *dir)
{
    if (!SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)) return 0;
    HMODULE util = load_from(dir, DLL("avutil", LIBAVUTIL_VERSION_MAJOR));
    HMODULE codec = load_from(dir, DLL("avcodec", LIBAVCODEC_VERSION_MAJOR));
    HMODULE format = load_from(dir, DLL("avformat", LIBAVFORMAT_VERSION_MAJOR));
    if (!util || !codec || !format) return 0;
    BIND(format, format_version, "avformat_version");
    BIND(codec, codec_version, "avcodec_version");
    BIND(util, util_version, "avutil_version");
    if (format_version() != LIBAVFORMAT_VERSION_INT || codec_version() != LIBAVCODEC_VERSION_INT ||
        util_version() != LIBAVUTIL_VERSION_INT) return 0;
    BIND(format, open_input, "avformat_open_input");
    BIND(format, close_input, "avformat_close_input");
    BIND(format, find_stream_info, "avformat_find_stream_info");
    BIND(format, match_stream, "avformat_match_stream_specifier");
    BIND(codec, descriptor, "avcodec_descriptor_get");
    BIND(util, dict_set, "av_dict_set");
    BIND(util, dict_free, "av_dict_free");
    BIND(util, log_callback, "av_log_set_callback");
    log_callback(log_message);
    return 1;
}

static int read_all(HANDLE stream, void *data, DWORD size)
{
    char *dest = data;
    while (size) {
        DWORD n;
        if (!ReadFile(stream, dest, size, &n, NULL) || !n) return 0;
        dest += n;
        size -= n;
    }
    return 1;
}

// Other demuxers, complex video layouts and problematic input use the existing FFprobe path.
static int describe(AVFormatContext *ctx, char *reply, size_t capacity)
{
    const char *format = ctx->iformat->name;
    if (strcmp(format, "matroska,webm") && strcmp(format, "mov,mp4,m4a,3gp,3g2,mj2")) return 0;
    AVStream *video = NULL;
    for (unsigned i = 0; i < ctx->nb_streams; i++) {
        AVStream *s = ctx->streams[i];
        if (s->codecpar->codec_type != AVMEDIA_TYPE_VIDEO) continue;
        if (video || match_stream(ctx, s, "V:0") != 1) return 0;
        video = s;
    }
    if (!video) return 0;
    const AVCodecParameters *c = video->codecpar;
    const AVCodecDescriptor *d = descriptor(c->codec_id);
    if (!d || (strcmp(d->name,"h264") && strcmp(d->name,"hevc") && strcmp(d->name,"vp8") &&
               strcmp(d->name,"vp9") && strcmp(d->name,"av1") && strcmp(d->name,"mpeg4"))) return 0;
    if (c->width <= 0 || c->height <= 0 || c->nb_coded_side_data || video->avg_frame_rate.num <= 0 ||
        video->avg_frame_rate.den <= 0 || video->time_base.num <= 0 || video->time_base.den <= 0 ||
        ctx->duration <= 0 || c->bit_rate < 0 || ctx->bit_rate <= 0) return 0;
    double duration = video->duration > 0 ? video->duration * av_q2d(video->time_base) : 0;
    return snprintf(reply, capacity, "%s\t%d\t%d\t%d/%d\t%.6f\t%.6f\t%lld\t%lld",
        d->name, c->width, c->height, video->avg_frame_rate.num, video->avg_frame_rate.den,
        duration, (double)ctx->duration / AV_TIME_BASE, (long long)c->bit_rate, (long long)ctx->bit_rate) > 0;
}

int wmain(int argc, wchar_t **argv)
{
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    if (argc != 2 || !initialize(argv[1])) return 2;
    printf("DVF1 %u %u %u\n", util_version(), codec_version(), format_version());
    fflush(stdout);
    HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    static char path[131073];
    uint32_t size;
    while (read_all(input, &size, sizeof size)) {
        if (!size || size >= sizeof path || !read_all(input, path, size) || memchr(path, 0, size)) return 3;
        path[size] = 0;
        AVFormatContext *ctx = NULL;
        AVDictionary *opts = NULL;
        char result[256] = {0};
        InterlockedExchange(&warned, 0);
        int ok = dict_set(&opts, "protocol_whitelist", "file,pipe", 0) == 0 &&
                 open_input(&ctx, path, NULL, &opts) >= 0 && find_stream_info(ctx, NULL) >= 0 &&
                 describe(ctx, result, sizeof result);
        dict_free(&opts);
        if (ctx) close_input(&ctx);
        if (puts(ok && !InterlockedCompareExchange(&warned,0,0) ? result : "-") < 0 || fflush(stdout)) return 4;
    }
    return 0;
}
