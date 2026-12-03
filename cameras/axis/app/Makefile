PROG = edgerec_axis
SRCS = edgerec_axis.c common.c config.c segstore.c writer.c live.c tracks.c video.c meta.c activity.c align.c substream.c api.c
PKGS = glib-2.0 gio-2.0 vdostream axstorage mdb

CIVETWEB_DIR ?= /opt/build/civetweb

CFLAGS += $(shell PKG_CONFIG_PATH=$(PKG_CONFIG_PATH) pkg-config --cflags $(PKGS))
CFLAGS += -I$(CIVETWEB_DIR)/include -std=gnu11 -O2
CFLAGS += -Wall -Wextra -Wformat=2 -Wpointer-arith -Wbad-function-cast \
          -Wstrict-prototypes -Wmissing-prototypes -Wdisabled-optimization \
          -Wfloat-equal -Werror
LDLIBS += $(shell PKG_CONFIG_PATH=$(PKG_CONFIG_PATH) pkg-config --libs $(PKGS))
LDLIBS += -L$(CIVETWEB_DIR) -lcivetweb -lpthread -lm -ldl

all: $(PROG)

$(PROG): $(SRCS) $(wildcard *.h)
	$(CC) $(SRCS) $(CFLAGS) $(LDFLAGS) $(LDLIBS) -o $@
	$(STRIP) $@

clean:
	rm -f $(PROG) *.o *.eap* *_LICENSE.txt package.conf* param.conf tmp*
