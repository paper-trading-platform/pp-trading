package book_test

import (
	"errors"
	"slices"
	"testing"

	"pptrade/trading/order-engine/internal/book"
)

// px is a price written as a decimal: raw value = decimal x 10^8 (ADR-010).
func px(whole int64) int64 { return whole * 100_000_000 }

func order(id string, side book.Side, limit int64) book.Order {
	return book.Order{ID: id, Symbol: "BTCUSDT", Side: side, LimitPrice: px(limit), Quantity: px(1)}
}

// the example book of docs/wp/E7.1.md, inserted in this order
func exampleBook(t *testing.T) *book.Book {
	t.Helper()
	b := book.New()
	for _, o := range []book.Order{
		order("b1", book.Buy, 100), order("b2", book.Buy, 101), order("b3", book.Buy, 102), order("b4", book.Buy, 101),
		order("s1", book.Sell, 105), order("s2", book.Sell, 106), order("s3", book.Sell, 105),
	} {
		if err := b.Insert(o); err != nil {
			t.Fatal(err)
		}
	}
	return b
}

func ids(orders []book.Order) []string {
	out := make([]string, 0, len(orders))
	for _, o := range orders {
		out = append(out, o.ID)
	}
	return out
}

func TestCrossedExamples(t *testing.T) {
	cases := []struct {
		name   string
		price  int64
		remove string
		want   []string
	}{
		{"between the sides", 103, "", nil},
		{"equal to a buy limit (inclusive)", 102, "", []string{"b3"}},
		{"ties keep insertion order", 101, "", []string{"b3", "b2", "b4"}},
		{"all buys", 99, "", []string{"b3", "b2", "b4", "b1"}},
		{"equal to a sell limit (inclusive)", 105, "", []string{"s1", "s3"}},
		{"all sells", 107, "", []string{"s1", "s3", "s2"}},
		{"after Remove(b2)", 101, "b2", []string{"b3", "b4"}},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			b := exampleBook(t)
			if c.remove != "" && !b.Remove(c.remove) {
				t.Fatalf("Remove(%s) = false", c.remove)
			}
			got := ids(b.Crossed("BTCUSDT", px(c.price)))
			if !slices.Equal(got, c.want) {
				t.Fatalf("Crossed(%d) = %v, want %v", c.price, got, c.want)
			}
		})
	}
	if got := exampleBook(t).Crossed("ETHUSDT", px(100)); len(got) != 0 {
		t.Fatalf("unknown symbol: %v", ids(got))
	}
}

func TestATickCanCrossBothSides(t *testing.T) {
	b := book.New()
	_ = b.Insert(order("buy", book.Buy, 100))
	_ = b.Insert(order("sell", book.Sell, 90)) // a sell priced below a buy: nobody trades with anybody here
	if got := ids(b.Crossed("BTCUSDT", px(95))); !slices.Equal(got, []string{"buy", "sell"}) {
		t.Fatalf("got %v, want the crossed buys first, then the crossed sells", got)
	}
}

func TestInsertIsIdempotentAndConflictsAreReported(t *testing.T) {
	b := exampleBook(t)
	if err := b.Insert(order("b1", book.Buy, 100)); err != nil {
		t.Fatalf("the same order again: %v", err)
	}
	if b.Len() != 7 {
		t.Fatalf("Len %d after inserting a present order again, want 7", b.Len())
	}
	if err := b.Insert(order("b1", book.Buy, 99)); !errors.Is(err, book.ErrConflict) {
		t.Fatalf("same ID with another limit: %v, want ErrConflict", err)
	}
	other := order("b1", book.Buy, 100)
	other.Symbol = "ETHUSDT"
	if err := b.Insert(other); !errors.Is(err, book.ErrConflict) {
		t.Fatalf("same ID in another symbol: %v, want ErrConflict (IDs are unique across symbols)", err)
	}
	if got := ids(b.Crossed("BTCUSDT", px(101))); !slices.Equal(got, []string{"b3", "b2", "b4"}) {
		t.Fatalf("a rejected insert changed the book: %v", got)
	}
}

func TestRemoveOfAnUnknownIDIsHarmless(t *testing.T) {
	b := exampleBook(t)
	if b.Remove("nope") {
		t.Fatal("Remove of an unknown ID returned true")
	}
	if !b.Remove("b1") || b.Remove("b1") {
		t.Fatal("the first Remove must return true and the second false (a redelivered event)")
	}
	if b.Len() != 6 {
		t.Fatalf("Len %d", b.Len())
	}
}

func TestInvalidOrdersAreRefused(t *testing.T) {
	good := order("x", book.Buy, 100)
	bad := map[string]func(o *book.Order){
		"empty ID":       func(o *book.Order) { o.ID = "" },
		"empty symbol":   func(o *book.Order) { o.Symbol = "" },
		"side zero":      func(o *book.Order) { o.Side = 0 },
		"side unknown":   func(o *book.Order) { o.Side = 7 },
		"price zero":     func(o *book.Order) { o.LimitPrice = 0 },
		"price negative": func(o *book.Order) { o.LimitPrice = -1 },
		"qty zero":       func(o *book.Order) { o.Quantity = 0 },
		"qty negative":   func(o *book.Order) { o.Quantity = -5 },
	}
	for name, mutate := range bad {
		t.Run(name, func(t *testing.T) {
			b := book.New()
			o := good
			mutate(&o)
			if err := b.Insert(o); !errors.Is(err, book.ErrInvalidOrder) {
				t.Fatalf("got %v, want ErrInvalidOrder", err)
			}
			if b.Len() != 0 {
				t.Fatal("an invalid order was stored")
			}
		})
	}
}

func TestCrossedChangesNothingAndReturnsAFreshSlice(t *testing.T) {
	b := exampleBook(t)
	before := map[string]book.Order{}
	for _, id := range []string{"b1", "b2", "b3", "b4", "s1", "s2", "s3"} {
		o, _ := b.Get(id)
		before[id] = o
	}
	first := b.Crossed("BTCUSDT", px(101))
	first[0].LimitPrice = 1 // mutate what was returned
	first[1] = book.Order{}
	if b.Len() != 7 {
		t.Fatalf("Len changed: %d", b.Len())
	}
	for id, o := range before {
		if got, ok := b.Get(id); !ok || got != o {
			t.Fatalf("Get(%s) changed to %+v", id, got)
		}
	}
	if got := ids(b.Crossed("BTCUSDT", px(101))); !slices.Equal(got, []string{"b3", "b2", "b4"}) {
		t.Fatalf("mutating the returned slice changed the next result: %v", got)
	}
}

func TestAReinsertAfterRemoveGoesToTheBackOfItsPriceLevel(t *testing.T) {
	b := exampleBook(t)
	b.Remove("b2")
	if err := b.Insert(order("b2", book.Buy, 101)); err != nil {
		t.Fatal(err)
	}
	if got := ids(b.Crossed("BTCUSDT", px(101))); !slices.Equal(got, []string{"b3", "b4", "b2"}) {
		t.Fatalf("got %v: a re-inserted order has a new sequence", got)
	}
}

func TestGetAndLenAcrossSymbols(t *testing.T) {
	b := exampleBook(t)
	eth := order("e1", book.Sell, 50)
	eth.Symbol = "ETHUSDT"
	if err := b.Insert(eth); err != nil {
		t.Fatal(err)
	}
	if b.Len() != 8 {
		t.Fatalf("Len %d", b.Len())
	}
	if got, ok := b.Get("e1"); !ok || got != eth {
		t.Fatalf("Get(e1) = %+v, %v", got, ok)
	}
	if _, ok := b.Get("missing"); ok {
		t.Fatal("Get of a missing ID returned true")
	}
	if got := ids(b.Crossed("ETHUSDT", px(60))); !slices.Equal(got, []string{"e1"}) {
		t.Fatalf("got %v", got)
	}
	if got := ids(b.Crossed("BTCUSDT", px(60))); !slices.Equal(got, []string{"b3", "b2", "b4", "b1"}) {
		t.Fatalf("another symbol's order leaked in: %v", got)
	}
}
