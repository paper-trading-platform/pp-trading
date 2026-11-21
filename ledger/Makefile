.PHONY: test lint

test:
	dotnet test Ledger.slnx

lint:
	dotnet format Ledger.slnx --verify-no-changes --exclude src/Ledger.Api/Infrastructure/Persistence/Migrations
