# pp-trading: fans out to each component's own targets.
COMPONENTS := ledger order-engine leaderboard

.PHONY: test lint

test lint:
	@for d in $(COMPONENTS); do \
		if ! $(MAKE) --no-print-directory -C $$d $@; then \
			printf '%s\n' "$@ failed in trading/$$d" >&2; \
			exit 1; \
		fi; \
	done
