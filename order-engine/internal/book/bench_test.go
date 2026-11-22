package book_test

import (
	"fmt"
	"math/rand/v2"
	"testing"

	"pptrade/trading/order-engine/internal/book"
)

// A side of one symbol with n open buy orders spread over a price range, so that a tick crosses a handful of them.
func filled(n int) (*book.Book, []book.Order) {
	b := book.New()
	rng := rand.New(rand.NewPCG(1, 2))
	orders := make([]book.Order, n)
	for i := range orders {
		orders[i] = book.Order{
			ID: fmt.Sprintf("o%d", i), Symbol: "BTCUSDT", Side: book.Buy,
			LimitPrice: int64(1+rng.IntN(1_000_000)) * 100, Quantity: 1,
		}
		_ = b.Insert(orders[i])
	}
	return b, orders
}

func BenchmarkBook(b *testing.B) {
	for _, n := range []int{1_000, 100_000} {
		b.Run(fmt.Sprintf("n=%d/Insert", n), func(b *testing.B) {
			bk, _ := filled(n)
			rng := rand.New(rand.NewPCG(3, 4))
			b.ResetTimer()
			for i := 0; i < b.N; i++ {
				id := fmt.Sprintf("x%d", i)
				_ = bk.Insert(book.Order{ID: id, Symbol: "BTCUSDT", Side: book.Buy, LimitPrice: int64(1+rng.IntN(1_000_000)) * 100, Quantity: 1})
				b.StopTimer()
				bk.Remove(id) // keep the book at n
				b.StartTimer()
			}
		})
		b.Run(fmt.Sprintf("n=%d/Remove", n), func(b *testing.B) {
			bk, orders := filled(n)
			b.ResetTimer()
			for i := 0; i < b.N; i++ {
				o := orders[i%n]
				bk.Remove(o.ID)
				b.StopTimer()
				_ = bk.Insert(o)
				b.StartTimer()
			}
		})
		b.Run(fmt.Sprintf("n=%d/Crossed~10", n), func(b *testing.B) {
			bk, _ := filled(n)
			// prices are spread uniformly over 100 .. 100,000,000; a tick at the top of the range crosses the ~10 highest limits
			price := int64(1_000_000-10*1_000_000/n) * 100
			b.ResetTimer()
			for i := 0; i < b.N; i++ {
				_ = bk.Crossed("BTCUSDT", price)
			}
		})
		b.Run(fmt.Sprintf("n=%d/Crossed none", n), func(b *testing.B) {
			bk, _ := filled(n)
			b.ResetTimer()
			for i := 0; i < b.N; i++ {
				_ = bk.Crossed("BTCUSDT", 1_000_001*100)
			}
		})
	}
}
