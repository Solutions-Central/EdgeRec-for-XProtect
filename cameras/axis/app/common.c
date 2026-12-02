#include "common.h"

const gchar* codec_name(guint32 codec) {
    return codec == CODEC_BEST ? "best" : codec == ERS_CODEC_AV1 ? "av1" : codec == ERS_CODEC_H265 ? "h265" : "h264";
}

const gchar* codec_label(guint32 codec) {
    return codec == CODEC_BEST ? "Best Available" : codec == ERS_CODEC_AV1 ? "AV1" : codec == ERS_CODEC_H265 ? "H.265" : "H.264";
}

#include <string.h>

static void put_u16(guint8* p, guint16 v) {
    p[0] = v & 0xffu;
    p[1] = (v >> 8) & 0xffu;
}

static void put_u32(guint8* p, guint32 v) {
    for (guint i = 0; i < 4; i++)
        p[i] = (v >> (8 * i)) & 0xffu;
}

static void put_i64(guint8* p, gint64 v) {
    guint64 u = (guint64)v;
    for (guint i = 0; i < 8; i++)
        p[i] = (u >> (8 * i)) & 0xffu;
}

static guint16 get_u16(const guint8* p) {
    return (guint16)(p[0] | (p[1] << 8));
}

static guint32 get_u32(const guint8* p) {
    guint32 v = 0;
    for (gint i = 3; i >= 0; i--)
        v = (v << 8) | p[i];
    return v;
}

static gint64 get_i64(const guint8* p) {
    guint64 v = 0;
    for (gint i = 7; i >= 0; i--)
        v = (v << 8) | p[i];
    return (gint64)v;
}

void ers_encode_header(const ErsHeader* h, guint8* out) {
    memset(out, 0, ERS_HEADER_SIZE);
    memcpy(out, ERS_MAGIC, 4);
    put_u32(out + 4, ERS_HEADER_SIZE);
    put_u32(out + 8, h->codec);
    put_u16(out + 12, h->width);
    put_u16(out + 14, h->height);
    put_i64(out + 16, h->start_us);
    put_u32(out + 24, h->fps_milli);
}

gboolean ers_decode_header(const guint8* in, ErsHeader* h) {
    if (memcmp(in, ERS_MAGIC, 4) != 0 || get_u32(in + 4) != ERS_HEADER_SIZE)
        return FALSE;
    h->codec     = get_u32(in + 8);
    h->width     = get_u16(in + 12);
    h->height    = get_u16(in + 14);
    h->start_us  = get_i64(in + 16);
    h->fps_milli = get_u32(in + 24);
    return TRUE;
}

void ers_encode_record(gint64 ts_us, guint32 size, guint32 flags, guint8* out) {
    put_i64(out, ts_us);
    put_u32(out + 8, size);
    put_u32(out + 12, flags);
}

void ers_decode_record(const guint8* in, gint64* ts_us, guint32* size, guint32* flags) {
    *ts_us = get_i64(in);
    *size  = get_u32(in + 8);
    *flags = get_u32(in + 12);
}

static const gchar* const track_names[TRACK_COUNT] = {"video", "scene", "objtrack", "activity"};

const gchar* track_name(guint track) {
    return track < TRACK_COUNT ? track_names[track] : "unknown";
}

gint track_from_name(const gchar* name) {
    for (guint i = 0; i < TRACK_COUNT; i++)
        if (g_strcmp0(name, track_names[i]) == 0)
            return (gint)i;
    return -1;
}
