CC ?= cc
CFLAGS ?= -O2 -std=c11 -Wall -Wextra -Werror
# The collector is one shared core (server/common) plus one sampler per OS.
ifeq ($(shell uname -s),Darwin)
PLATFORM := macos
PLATFORM_FLAGS := -D_DARWIN_C_SOURCE -framework IOKit -framework CoreFoundation
else
PLATFORM := linux
PLATFORM_FLAGS := -D_GNU_SOURCE
endif
SERVER_SOURCES := server/common/server.c server/common/procs.c server/$(PLATFORM)/collector.c
.PHONY: server test mac-client clean
server: bin/remote-stats-server
bin/remote-stats-server: $(SERVER_SOURCES) server/common/server.h
	mkdir -p bin
	$(CC) $(CFLAGS) -Iserver/common $(SERVER_SOURCES) -lm $(PLATFORM_FLAGS) -o $@.tmp
	mv $@.tmp $@
test: server
	python3 -m unittest discover -s server -p 'test_*.py' -v
mac-client:
	./clients/macos/build.sh
clean:
	rm -rf bin build
