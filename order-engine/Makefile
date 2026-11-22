.PHONY: test lint bench

test:
	go test -race ./...

lint:
	@test -z "$$(gofmt -l .)" || { echo "gofmt needed on:"; gofmt -l .; exit 1; }
	go vet ./...

bench:
	go test -run '^$$' -bench . -benchmem ./internal/book/
