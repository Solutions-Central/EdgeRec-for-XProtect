#include "activity.h"

#include <fcntl.h>
#include <inttypes.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>

#include "common.h"
#include "segstore.h"
#include "tracks.h"

/* A period ends after this long without the objects; long periods are split so queries can bound their look-back. */
#define ACTIVITY_GAP_US        (3 * G_USEC_PER_SEC)
#define ACTIVITY_MAX_PERIOD_US ((gint64)600 * G_USEC_PER_SEC)

typedef struct {
    gint64 start_us;
    gint64 end_us;
    guint kinds;
} Period;

static GMutex lock;
static gboolean open_period = FALSE;
static Period current;

static void store_locked(void) {
    gchar* json = g_strdup_printf("{\"start\":%" G_GINT64_FORMAT ",\"end\":%" G_GINT64_FORMAT ",\"kinds\":%u}",
                                  current.start_us,
                                  current.end_us,
                                  current.kinds);
    writer_append(track_writer(TRACK_ACTIVITY), current.start_us, ERS_FLAG_KEY, (const guint8*)json, (guint32)strlen(json));
    g_free(json);
    open_period = FALSE;
}

void activity_note(gint64 utc_us, guint kinds) {
    g_mutex_lock(&lock);
    if (open_period && (utc_us - current.end_us > ACTIVITY_GAP_US || utc_us - current.start_us > ACTIVITY_MAX_PERIOD_US))
        store_locked();
    if (kinds) {
        if (!open_period) {
            current.start_us = utc_us;
            current.kinds    = 0;
            open_period      = TRUE;
        }
        current.end_us = utc_us;
        current.kinds |= kinds;
    }
    g_mutex_unlock(&lock);
}

void activity_flush(void) {
    g_mutex_lock(&lock);
    if (open_period)
        store_locked();
    g_mutex_unlock(&lock);
}

static gint cmp_period(gconstpointer a, gconstpointer b) {
    const Period* x = a;
    const Period* y = b;
    return (x->start_us > y->start_us) - (x->start_us < y->start_us);
}

/* Reads the periods stored in one activity segment file. */
static void read_segment(const gchar* path, GArray* out) {
    int fd = open(path, O_RDONLY);
    if (fd < 0)
        return;
    guint8 hb[ERS_HEADER_SIZE];
    ErsHeader h;
    if (read(fd, hb, ERS_HEADER_SIZE) == (ssize_t)ERS_HEADER_SIZE && ers_decode_header(hb, &h)) {
        guint8 rb[ERS_RECORD_SIZE];
        while (read(fd, rb, ERS_RECORD_SIZE) == (ssize_t)ERS_RECORD_SIZE) {
            gint64 ts;
            guint32 size, flags;
            ers_decode_record(rb, &ts, &size, &flags);
            if (size == 0 || size > 512)
                break;
            gchar buf[513];
            if (read(fd, buf, size) != (ssize_t)size)
                break;
            buf[size] = '\0';
            int64_t s, e;
            unsigned k;
            if (sscanf(buf, "{\"start\":%" SCNd64 ",\"end\":%" SCNd64 ",\"kinds\":%u}", &s, &e, &k) == 3) {
                Period p = {.start_us = s, .end_us = e, .kinds = k};
                g_array_append_val(out, p);
            }
        }
    }
    close(fd);
}

void activity_append_json(GString* json, gint64 from_us, gint64 to_us, guint kinds, gint64 gap_us) {
    GArray* all = g_array_new(FALSE, FALSE, sizeof(Period));
    /* The segment being written first: its periods reach the store only when it is finished, which is an hour
     * or more after they happened. Reading it before the store means a segment finished in between is seen
     * twice (the copies merge below) rather than not at all. */
    gchar* part = writer_flush_part(track_writer(TRACK_ACTIVITY));
    if (part)
        read_segment(part, all);
    g_free(part);
    gboolean truncated = FALSE;
    gint64 look_back   = from_us > G_MININT64 + ACTIVITY_MAX_PERIOD_US ? from_us - ACTIVITY_MAX_PERIOD_US : from_us;
    GArray* segs       = segstore_query(TRACK_ACTIVITY, look_back, to_us, 100000, &truncated);
    for (guint i = 0; i < segs->len; i++) {
        gchar* path = segstore_segment_path(TRACK_ACTIVITY, g_array_index(segs, SegInfo, i).start_us, NULL);
        if (path)
            read_segment(path, all);
        g_free(path);
    }
    g_array_free(segs, TRUE);
    g_mutex_lock(&lock);
    if (open_period)
        g_array_append_val(all, current);
    g_mutex_unlock(&lock);
    g_array_sort(all, cmp_period);

    g_string_append(json, "{\"ranges\":[");
    guint n = 0;
    gboolean have = FALSE;
    Period run = {0};
    for (guint i = 0; i < all->len; i++) {
        Period p = g_array_index(all, Period, i);
        if (!(p.kinds & kinds) || p.end_us < from_us || p.start_us > to_us)
            continue;
        if (have && p.start_us - run.end_us <= gap_us) {
            run.end_us = MAX(run.end_us, p.end_us);
            run.kinds |= p.kinds;
            continue;
        }
        if (have)
            g_string_append_printf(json, "%s[%" G_GINT64_FORMAT ",%" G_GINT64_FORMAT ",%u]", n++ ? "," : "", run.start_us, run.end_us, run.kinds);
        run  = p;
        have = TRUE;
    }
    if (have)
        g_string_append_printf(json, "%s[%" G_GINT64_FORMAT ",%" G_GINT64_FORMAT ",%u]", n++ ? "," : "", run.start_us, run.end_us, run.kinds);
    g_string_append(json, "]}");
    g_array_free(all, TRUE);
}
