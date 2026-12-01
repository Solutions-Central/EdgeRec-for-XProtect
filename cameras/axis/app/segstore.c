#include "segstore.h"

#include <errno.h>
#include <fcntl.h>
#include <glib/gstdio.h>
#include <inttypes.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/statvfs.h>
#include <syslog.h>
#include <time.h>
#include <unistd.h>

#include "common.h"

/* Retention: start deleting below LOW % free, stop at HIGH % free, bounded work per call. */
#define RETENTION_LOW_PCT      5.0
#define RETENTION_HIGH_PCT     6.0
#define RETENTION_MAX_PER_CALL 400u
#define RETENTION_RESTAT_EVERY 32u

static GMutex lock;
static gchar* root_dir = NULL;
static GArray* idx[TRACK_COUNT];    /* SegInfo sorted by start_us */
static guint64 track_bytes[TRACK_COUNT];
static guint64 deleted_total = 0;

static void hour_name(gint64 start_us, gchar* out, gsize len) {
    time_t t = (time_t)(start_us / G_USEC_PER_SEC);
    struct tm tm;
    gmtime_r(&t, &tm);
    strftime(out, len, "%Y%m%d%H", &tm);
}

static gchar* hour_dir_locked(guint track, gint64 start_us) {
    gchar hour[16];
    hour_name(start_us, hour, sizeof hour);
    return g_build_filename(root_dir, track_name(track), hour, NULL);
}

static gchar* final_path_locked(guint track, gint64 start_us, gint64 end_us) {
    gchar* dir  = hour_dir_locked(track, start_us);
    gchar* name = g_strdup_printf("%" G_GINT64_FORMAT "_%" G_GINT64_FORMAT ".ers", start_us, end_us);
    gchar* path = g_build_filename(dir, name, NULL);
    g_free(name);
    g_free(dir);
    return path;
}

static gint cmp_start(gconstpointer a, gconstpointer b) {
    const SegInfo* x = a;
    const SegInfo* y = b;
    return (x->start_us > y->start_us) - (x->start_us < y->start_us);
}

/* First position whose start_us >= start_us. */
static guint lower_bound(GArray* a, gint64 start_us) {
    guint lo = 0, hi = a->len;
    while (lo < hi) {
        guint mid = lo + (hi - lo) / 2;
        if (g_array_index(a, SegInfo, mid).start_us < start_us)
            lo = mid + 1;
        else
            hi = mid;
    }
    return lo;
}

static void index_insert_locked(guint track, const SegInfo* s) {
    GArray* a = idx[track];
    guint pos = lower_bound(a, s->start_us);
    if (pos < a->len && g_array_index(a, SegInfo, pos).start_us == s->start_us) {
        SegInfo* old = &g_array_index(a, SegInfo, pos);
        track_bytes[track] -= old->bytes;
        *old = *s;
    } else {
        g_array_insert_vals(a, pos, s, 1);
    }
    track_bytes[track] += s->bytes;
}

/* Truncates an unfinished segment to its last complete record. Returns FALSE (and deletes it) if empty. */
static gboolean recover_part(const gchar* path, SegInfo* out) {
    int fd = open(path, O_RDONLY);
    if (fd < 0)
        return FALSE;
    struct stat st;
    guint64 fsize = 0, off = 0, good = 0;
    gint64 start = 0, last = 0;
    guint records = 0;
    guint8 hb[ERS_HEADER_SIZE];
    ErsHeader h = {0};
    if (fstat(fd, &st) == 0)
        fsize = (guint64)st.st_size;
    if (fsize >= ERS_HEADER_SIZE && pread(fd, hb, ERS_HEADER_SIZE, 0) == (ssize_t)ERS_HEADER_SIZE &&
        ers_decode_header(hb, &h)) {
        start = h.start_us;
        off   = ERS_HEADER_SIZE;
        while (off + ERS_RECORD_SIZE <= fsize) {
            guint8 rb[ERS_RECORD_SIZE];
            gint64 ts;
            guint32 size, flags;
            if (pread(fd, rb, ERS_RECORD_SIZE, (off_t)off) != (ssize_t)ERS_RECORD_SIZE)
                break;
            ers_decode_record(rb, &ts, &size, &flags);
            if (size == 0 || size > ERS_MAX_FRAME || off + ERS_RECORD_SIZE + size > fsize)
                break;
            off += ERS_RECORD_SIZE + size;
            good = off;
            last = ts;
            records++;
        }
    }
    close(fd);
    if (records == 0 || truncate(path, (off_t)good) != 0) {
        g_unlink(path);
        return FALSE;
    }
    out->start_us = start;
    out->end_us   = last;
    out->bytes    = good;
    return TRUE;
}

static void scan_track_locked(guint track) {
    gchar* tdir = g_build_filename(root_dir, track_name(track), NULL);
    GDir* top   = g_dir_open(tdir, 0, NULL);
    GArray* a   = idx[track];
    guint recovered = 0;
    if (top) {
        const gchar* hname;
        while ((hname = g_dir_read_name(top)) != NULL) {
            if (strlen(hname) != 10)
                continue;
            gchar* hdir = g_build_filename(tdir, hname, NULL);
            GDir* d     = g_dir_open(hdir, 0, NULL);
            GPtrArray* parts = g_ptr_array_new_with_free_func(g_free);
            if (d) {
                const gchar* fname;
                while ((fname = g_dir_read_name(d)) != NULL) {
                    int64_t s, e;
                    if (g_str_has_suffix(fname, ".part")) {
                        g_ptr_array_add(parts, g_build_filename(hdir, fname, NULL));
                    } else if (g_str_has_suffix(fname, ".ers") &&
                               sscanf(fname, "%" SCNd64 "_%" SCNd64, &s, &e) == 2) {
                        gchar* path = g_build_filename(hdir, fname, NULL);
                        GStatBuf st;
                        if (g_stat(path, &st) == 0) {
                            SegInfo si = {.start_us = s, .end_us = e, .bytes = (guint64)st.st_size};
                            g_array_append_val(a, si);
                        }
                        g_free(path);
                    }
                }
                g_dir_close(d);
            }
            /* Recover after the directory listing is closed so renamed files are not listed twice. */
            for (guint i = 0; i < parts->len; i++) {
                const gchar* part = g_ptr_array_index(parts, i);
                SegInfo si;
                if (recover_part(part, &si)) {
                    gchar* fin = final_path_locked(track, si.start_us, si.end_us);
                    if (g_rename(part, fin) == 0) {
                        g_array_append_val(a, si);
                        recovered++;
                    }
                    g_free(fin);
                }
            }
            g_ptr_array_free(parts, TRUE);
            g_free(hdir);
        }
        g_dir_close(top);
    }
    g_array_sort(a, cmp_start);
    track_bytes[track] = 0;
    for (guint i = 0; i < a->len; i++)
        track_bytes[track] += g_array_index(a, SegInfo, i).bytes;
    if (recovered)
        syslog(LOG_INFO, "%s: recovered %u unfinished segment(s)", track_name(track), recovered);
    g_free(tdir);
}

void segstore_open(const gchar* root) {
    g_mutex_lock(&lock);
    g_free(root_dir);
    root_dir   = g_strdup(root);
    gint64 t0  = g_get_monotonic_time();
    for (guint t = 0; t < TRACK_COUNT; t++) {
        gchar* tdir = g_build_filename(root_dir, track_name(t), NULL);
        if (g_mkdir_with_parents(tdir, 0750) != 0)
            syslog(LOG_ERR, "Cannot create %s: %s", tdir, g_strerror(errno));
        g_free(tdir);
        if (idx[t])
            g_array_free(idx[t], TRUE);
        idx[t] = g_array_new(FALSE, FALSE, sizeof(SegInfo));
        scan_track_locked(t);
    }
    syslog(LOG_INFO,
           "Store %s opened in %" G_GINT64_FORMAT " ms: video %u, scene %u, objtrack %u, activity %u segments",
           root_dir,
           (g_get_monotonic_time() - t0) / 1000,
           idx[TRACK_VIDEO]->len,
           idx[TRACK_SCENE]->len,
           idx[TRACK_OBJTRACK]->len,
           idx[TRACK_ACTIVITY]->len);
    g_mutex_unlock(&lock);
}

void segstore_close(void) {
    g_mutex_lock(&lock);
    for (guint t = 0; t < TRACK_COUNT; t++) {
        if (idx[t])
            g_array_free(idx[t], TRUE);
        idx[t]         = NULL;
        track_bytes[t] = 0;
    }
    g_free(root_dir);
    root_dir = NULL;
    g_mutex_unlock(&lock);
}

gchar* segstore_part_path(guint track, gint64 start_us) {
    gchar* path = NULL;
    g_mutex_lock(&lock);
    if (root_dir && track < TRACK_COUNT) {
        gchar* dir = hour_dir_locked(track, start_us);
        if (g_mkdir_with_parents(dir, 0750) == 0) {
            gchar* name = g_strdup_printf("%" G_GINT64_FORMAT ".part", start_us);
            path        = g_build_filename(dir, name, NULL);
            g_free(name);
        } else {
            syslog(LOG_WARNING, "Cannot create %s: %s", dir, g_strerror(errno));
        }
        g_free(dir);
    }
    g_mutex_unlock(&lock);
    return path;
}

gboolean segstore_commit(guint track, const gchar* part_path, gint64 start_us, gint64 end_us, guint64 bytes) {
    gboolean ok = FALSE;
    g_mutex_lock(&lock);
    if (root_dir && track < TRACK_COUNT) {
        gchar* fin = final_path_locked(track, start_us, end_us);
        if (g_rename(part_path, fin) == 0) {
            SegInfo s = {.start_us = start_us, .end_us = end_us, .bytes = bytes};
            index_insert_locked(track, &s);
            ok = TRUE;
        } else {
            syslog(LOG_WARNING, "Cannot rename %s: %s", part_path, g_strerror(errno));
        }
        g_free(fin);
    }
    g_mutex_unlock(&lock);
    return ok;
}

gchar* segstore_segment_path(guint track, gint64 start_us, SegInfo* out) {
    gchar* path = NULL;
    g_mutex_lock(&lock);
    if (root_dir && track < TRACK_COUNT) {
        GArray* a = idx[track];
        guint pos = lower_bound(a, start_us);
        if (pos < a->len && g_array_index(a, SegInfo, pos).start_us == start_us) {
            const SegInfo* s = &g_array_index(a, SegInfo, pos);
            if (out)
                *out = *s;
            path = final_path_locked(track, s->start_us, s->end_us);
        }
    }
    g_mutex_unlock(&lock);
    return path;
}

gchar* segstore_segment_at(guint track, gint64 t_us, SegInfo* out) {
    gchar* path = NULL;
    g_mutex_lock(&lock);
    if (root_dir && track < TRACK_COUNT && t_us < G_MAXINT64) {
        GArray* a = idx[track];
        guint pos = lower_bound(a, t_us + 1); /* first segment starting after t_us */
        if (pos > 0) {
            const SegInfo* s = &g_array_index(a, SegInfo, pos - 1);
            if (out)
                *out = *s;
            path = final_path_locked(track, s->start_us, s->end_us);
        }
    }
    g_mutex_unlock(&lock);
    return path;
}

GArray* segstore_query(guint track, gint64 from_us, gint64 to_us, guint limit, gboolean* truncated) {
    GArray* out = g_array_new(FALSE, FALSE, sizeof(SegInfo));
    *truncated  = FALSE;
    g_mutex_lock(&lock);
    if (root_dir && track < TRACK_COUNT) {
        GArray* a = idx[track];
        /* Segments of one track do not overlap, so end_us is sorted too. */
        guint lo = 0, hi = a->len;
        while (lo < hi) {
            guint mid = lo + (hi - lo) / 2;
            if (g_array_index(a, SegInfo, mid).end_us < from_us)
                lo = mid + 1;
            else
                hi = mid;
        }
        for (guint i = lo; i < a->len; i++) {
            const SegInfo* s = &g_array_index(a, SegInfo, i);
            if (s->start_us > to_us)
                break;
            if (out->len >= limit) {
                *truncated = TRUE;
                break;
            }
            g_array_append_vals(out, s, 1);
        }
    }
    g_mutex_unlock(&lock);
    return out;
}

static gboolean disk_usage(const gchar* dir, guint64* total, guint64* avail) {
    struct statvfs v;
    if (statvfs(dir, &v) != 0 || v.f_blocks == 0)
        return FALSE;
    *total = (guint64)v.f_blocks * v.f_frsize;
    *avail = (guint64)v.f_bavail * v.f_frsize;
    return TRUE;
}

void segstore_stats(guint track, StoreStats* out) {
    memset(out, 0, sizeof *out);
    g_mutex_lock(&lock);
    out->deleted_total = deleted_total;
    if (root_dir && track < TRACK_COUNT && idx[track]) {
        GArray* a  = idx[track];
        out->open  = TRUE;
        out->count = a->len;
        out->bytes = track_bytes[track];
        if (a->len) {
            out->oldest_us = g_array_index(a, SegInfo, 0).start_us;
            out->newest_us = g_array_index(a, SegInfo, a->len - 1).end_us;
        }
        disk_usage(root_dir, &out->disk_total, &out->disk_free);
    }
    g_mutex_unlock(&lock);
}

#define HISTOGRAM_JOIN_US ((gint64)G_USEC_PER_SEC)

void segstore_histogram(guint track, gint64 from_us, gint64 bucket_us, guint count, gdouble* bytes, gdouble* seconds) {
    if (bucket_us <= 0 || count == 0)
        return;
    gint64 to_us = from_us + bucket_us * (gint64)count;
    g_mutex_lock(&lock);
    if (root_dir && track < TRACK_COUNT && idx[track]) {
        GArray* a = idx[track];
        guint lo = 0, hi = a->len;
        while (lo < hi) {
            guint mid = lo + (hi - lo) / 2;
            if (g_array_index(a, SegInfo, mid).end_us + HISTOGRAM_JOIN_US < from_us)
                lo = mid + 1;
            else
                hi = mid;
        }
        for (guint i = lo; i < a->len; i++) {
            const SegInfo* s = &g_array_index(a, SegInfo, i);
            if (s->start_us >= to_us)
                break;
            gint64 end = s->end_us;
            if (i + 1 < a->len) {
                gint64 next = g_array_index(a, SegInfo, i + 1).start_us;
                if (next > end && next - end <= HISTOGRAM_JOIN_US)
                    end = next;
            }
            gint64 len = end - s->start_us;
            if (len <= 0) {
                if (s->start_us >= from_us)
                    bytes[(s->start_us - from_us) / bucket_us] += (gdouble)s->bytes;
                continue;
            }
            gint64 t = MAX(s->start_us, from_us), stop = MIN(end, to_us);
            while (t < stop) {
                guint b      = (guint)((t - from_us) / bucket_us);
                gint64 e     = MIN(stop, from_us + (gint64)(b + 1) * bucket_us);
                gdouble part = (gdouble)(e - t);
                bytes[b] += (gdouble)s->bytes * part / (gdouble)len;
                if (seconds)
                    seconds[b] += part / (gdouble)G_USEC_PER_SEC;
                t = e;
            }
        }
    }
    g_mutex_unlock(&lock);
}

static gdouble free_pct(void) {
    guint64 total = 0, avail = 0;
    if (!disk_usage(root_dir, &total, &avail))
        return 100.0;
    return 100.0 * (gdouble)avail / (gdouble)total;
}

void segstore_enforce_retention(void) {
    g_mutex_lock(&lock);
    if (!root_dir) {
        g_mutex_unlock(&lock);
        return;
    }
    gdouble pct = free_pct();
    if (pct >= RETENTION_LOW_PCT) {
        g_mutex_unlock(&lock);
        return;
    }
    gdouble before = pct;
    guint removed[TRACK_COUNT] = {0};
    guint total_removed        = 0;
    GHashTable* dirs = g_hash_table_new_full(g_str_hash, g_str_equal, g_free, NULL);

    /* Delete the globally oldest segment each step, always keeping the newest one of each track. */
    while (total_removed < RETENTION_MAX_PER_CALL && pct < RETENTION_HIGH_PCT) {
        gint pick       = -1;
        gint64 pick_ts  = G_MAXINT64;
        for (guint t = 0; t < TRACK_COUNT; t++) {
            GArray* a = idx[t];
            if (removed[t] + 1 < a->len) {
                gint64 ts = g_array_index(a, SegInfo, removed[t]).start_us;
                if (ts < pick_ts) {
                    pick_ts = ts;
                    pick    = (gint)t;
                }
            }
        }
        if (pick < 0)
            break;
        guint t          = (guint)pick;
        const SegInfo* s = &g_array_index(idx[t], SegInfo, removed[t]);
        gchar* path      = final_path_locked(t, s->start_us, s->end_us);
        if (g_unlink(path) != 0 && errno != ENOENT)
            syslog(LOG_WARNING, "Cannot delete %s: %s", path, g_strerror(errno));
        g_hash_table_add(dirs, g_path_get_dirname(path));
        g_free(path);
        track_bytes[t] -= s->bytes;
        removed[t]++;
        total_removed++;
        if (total_removed % RETENTION_RESTAT_EVERY == 0)
            pct = free_pct();
    }
    for (guint t = 0; t < TRACK_COUNT; t++)
        if (removed[t])
            g_array_remove_range(idx[t], 0, removed[t]);
    /* Remove hour directories that are now empty (rmdir fails harmlessly otherwise). */
    GHashTableIter it;
    gpointer key;
    g_hash_table_iter_init(&it, dirs);
    while (g_hash_table_iter_next(&it, &key, NULL))
        g_rmdir((const gchar*)key);
    g_hash_table_destroy(dirs);
    deleted_total += total_removed;
    pct = free_pct();
    g_mutex_unlock(&lock);
    if (total_removed)
        syslog(LOG_INFO,
               "Retention: deleted %u segments (video %u, scene %u, objtrack %u, activity %u); free %.1f%% -> %.1f%%",
               total_removed,
               removed[TRACK_VIDEO],
               removed[TRACK_SCENE],
               removed[TRACK_OBJTRACK],
               removed[TRACK_ACTIVITY],
               before,
               pct);
}
