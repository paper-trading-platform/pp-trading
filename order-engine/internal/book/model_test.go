package book_test

import (
	"fmt"
	"math/rand/v2"
	"slices"
	"testing"

	"pptrade/trading/order-engine/internal/book"
)

// model is the naive reference: a plain slice in insertion order, scanned in full, filtered by the crossing rule and sorted by the
// ordering rule (crossed buys by limit descending, then crossed sells by limit ascending, ties by insertion order).
type model struct {
	orders []book.Order // insertion order; a re-insert goes to the back
}

func (m *model) insert(o book.Order) error {
	for _, e := range m.orders {
		if e.ID == o.ID {
			if e == o {
				return nil
			}
			return book.ErrConflict
		}
	}
	m.orders = append(m.orders, o)
	return nil
}

func (m *model) remove(id string) bool {
	for i, e := range m.orders {
		if e.ID == id {
			m.orders = slices.Delete(m.orders, i, i+1)
			return true
		}
	}
	return false
}

func (m *model) crossed(symbol string, price int64) []book.Order {
	var buys, sells []book.Order
	for _, o := range m.orders { // insertion order, so the stable sorts below keep ties oldest first
		switch {
		case o.Symbol != symbol:
		case o.Side == book.Buy && price <= o.LimitPrice:
			buys = append(buys, o)
		case o.Side == book.Sell && price >= o.LimitPrice:
			sells = append(sells, o)
		}
	}
	slices.SortStableFunc(buys, func(a, b book.Order) int { return int(b.LimitPrice - a.LimitPrice) })
	slices.SortStableFunc(sells, func(a, b book.Order) int { return int(a.LimitPrice - b.LimitPrice) })
	return append(buys, sells...)
}

func (m *model) get(id string) (book.Order, bool) {
	for _, o := range m.orders {
		if o.ID == id {
			return o, true
		}
	}
	return book.Order{}, false
}

// TestAgainstTheNaiveModel runs random sequences of Insert, Remove and Crossed over a few symbols and a narrow price range, so that
// ties are common, and compares the book with the model after every step, including the order of every result.
func TestAgainstTheNaiveModel(t *testing.T) {
	symbols := []string{"AAAUSDT", "BBBUSDT", "CCCUSDT"}
	for seed := uint64(1); seed <= 300; seed++ {
		rng := rand.New(rand.NewPCG(seed, 99))
		b, m := book.New(), &model{}
		nextID := 0
		for step := 0; step < 400; step++ {
			switch rng.IntN(10) {
			case 0, 1, 2, 3: // insert a new order
				nextID++
				o := book.Order{
					ID: fmt.Sprintf("o%d", nextID), Symbol: symbols[rng.IntN(len(symbols))],
					Side: book.Side(1 + rng.IntN(2)), LimitPrice: int64(98+rng.IntN(5)) * 100_000_000, Quantity: int64(1+rng.IntN(9)) * 1_000_000,
				}
				if e1, e2 := b.Insert(o), m.insert(o); (e1 == nil) != (e2 == nil) {
					t.Fatalf("seed %d step %d: Insert errors differ: %v vs %v", seed, step, e1, e2)
				}
			case 4: // redeliver an existing order exactly, or with another limit
				if len(m.orders) == 0 {
					continue
				}
				o := m.orders[rng.IntN(len(m.orders))]
				if rng.IntN(2) == 0 {
					o.LimitPrice += 100_000_000
				}
				e1, e2 := b.Insert(o), m.insert(o)
				if (e1 == nil) != (e2 == nil) {
					t.Fatalf("seed %d step %d: redelivered Insert errors differ: %v vs %v", seed, step, e1, e2)
				}
			case 5, 6: // remove an existing or an unknown order
				id := fmt.Sprintf("o%d", 1+rng.IntN(nextID+1))
				if got, want := b.Remove(id), m.remove(id); got != want {
					t.Fatalf("seed %d step %d: Remove(%s) = %v, model %v", seed, step, id, got, want)
				}
			default: // ask what a tick crosses
				sym := symbols[rng.IntN(len(symbols))]
				price := int64(97+rng.IntN(7)) * 100_000_000
				got, want := b.Crossed(sym, price), m.crossed(sym, price)
				if !slices.Equal(got, want) && !(len(got) == 0 && len(want) == 0) {
					t.Fatalf("seed %d step %d: Crossed(%s, %d)\n got  %v\n want %v", seed, step, sym, price, got, want)
				}
			}
			if b.Len() != len(m.orders) {
				t.Fatalf("seed %d step %d: Len %d, model %d", seed, step, b.Len(), len(m.orders))
			}
		}
		for _, o := range m.orders {
			if got, ok := b.Get(o.ID); !ok || got != o {
				t.Fatalf("seed %d: Get(%s) = %+v, %v; model %+v", seed, o.ID, got, ok, o)
			}
		}
	}
}

// FuzzAgainstTheNaiveModel is the same comparison driven by Go's fuzzer: each byte of the input is one operation.
func FuzzAgainstTheNaiveModel(f *testing.F) {
	f.Add([]byte{0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15})
	f.Fuzz(func(t *testing.T, ops []byte) {
		b, m := book.New(), &model{}
		n := 0
		for _, op := range ops {
			switch op % 4 {
			case 0, 1:
				n++
				o := book.Order{ID: fmt.Sprintf("o%d", n), Symbol: "S" + string(rune('A'+op/4%2)), Side: book.Side(1 + op/8%2), LimitPrice: int64(99+op/16%3) * 100_000_000, Quantity: 1}
				_ = b.Insert(o)
				_ = m.insert(o)
			case 2:
				id := fmt.Sprintf("o%d", 1+int(op/4)%(n+1))
				if b.Remove(id) != m.remove(id) {
					t.Fatalf("Remove(%s) differs", id)
				}
			case 3:
				sym, price := "S"+string(rune('A'+op/4%2)), int64(98+op/8%5)*100_000_000
				got, want := b.Crossed(sym, price), m.crossed(sym, price)
				if !slices.Equal(got, want) && !(len(got) == 0 && len(want) == 0) {
					t.Fatalf("Crossed differs: %v vs %v", got, want)
				}
			}
		}
	})
}
