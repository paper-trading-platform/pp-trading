// Package book is the in-memory book of open limit orders of the order engine (E7.1): per symbol a buy side and a sell side, each sorted
// by limit price, answering "which orders does a tick at price P cross?" without changing anything.
//
// Prices and quantities are int64 in the contract's fixed scale (ADR-010); there is no float anywhere. The crossing rule is inclusive and
// is the ledger's (E6.10 fills a buy at min(limit, tick) and a sell at max(limit, tick), so a tick equal to the limit is a fill): a buy
// is crossed when price <= limit, a sell when price >= limit.
package book

import (
	"errors"

	"github.com/google/btree"
)

// Side is the side of an order.
type Side int

const (
	Buy Side = iota + 1
	Sell
)

// Order is one open limit order. Quantity is kept for the callers; the book never changes it.
type Order struct {
	ID         string
	Symbol     string
	Side       Side
	LimitPrice int64
	Quantity   int64
}

var (
	// ErrInvalidOrder: an empty ID or symbol, an unknown side, or a price or quantity that is not above zero.
	ErrInvalidOrder = errors.New("book: invalid order")
	// ErrConflict: an order with this ID is in the book with other fields. IDs are unique across all symbols.
	ErrConflict = errors.New("book: an order with this ID exists with different fields")
)

// item is what a tree holds: the order and the book's own insertion counter. Ordering by (price, seq) makes every key unique, so two
// orders at one price never replace each other, and the counter (not wall-clock time) keeps the order of equal prices deterministic.
type item struct {
	order Order
	seq   uint64
}

func less(a, b item) bool {
	if a.order.LimitPrice != b.order.LimitPrice {
		return a.order.LimitPrice < b.order.LimitPrice
	}
	return a.seq < b.seq
}

type symbolBook struct {
	buys, sells *btree.BTreeG[item]
}

func newSymbolBook() *symbolBook {
	return &symbolBook{buys: btree.NewG(32, less), sells: btree.NewG(32, less)}
}

func (s *symbolBook) side(side Side) *btree.BTreeG[item] {
	if side == Buy {
		return s.buys
	}
	return s.sells
}

// Book holds the open orders of every symbol.
//
// A Book is NOT safe for concurrent use: it has no locks. The trigger loop (E7.2) gives it a single owner.
type Book struct {
	symbols map[string]*symbolBook
	byID    map[string]item // the exact tree item of every order, which Remove needs
	seq     uint64
}

// New returns an empty book.
func New() *Book {
	return &Book{symbols: map[string]*symbolBook{}, byID: map[string]item{}}
}

func valid(o Order) bool {
	return o.ID != "" && o.Symbol != "" && (o.Side == Buy || o.Side == Sell) && o.LimitPrice > 0 && o.Quantity > 0
}

// Insert adds an order, O(log n). It is idempotent: an ID that is present with identical fields is a no-op (nil); the same ID with
// other fields is ErrConflict. A re-insert after Remove is a new order and goes to the back of its price level.
func (b *Book) Insert(o Order) error {
	if !valid(o) {
		return ErrInvalidOrder
	}
	if existing, ok := b.byID[o.ID]; ok {
		if existing.order == o {
			return nil
		}
		return ErrConflict
	}
	b.seq++
	it := item{order: o, seq: b.seq}
	sb := b.symbols[o.Symbol]
	if sb == nil {
		sb = newSymbolBook()
		b.symbols[o.Symbol] = sb
	}
	sb.side(o.Side).ReplaceOrInsert(it)
	b.byID[o.ID] = it
	return nil
}

// Remove deletes an order, O(log n), and reports whether it was there. An unknown ID is not an error: a redelivered "filled" or
// "cancelled" event must be harmless.
func (b *Book) Remove(id string) bool {
	it, ok := b.byID[id]
	if !ok {
		return false
	}
	b.symbols[it.order.Symbol].side(it.order.Side).Delete(it)
	delete(b.byID, id)
	return true
}

// Get returns an order by ID, O(1).
func (b *Book) Get(id string) (Order, bool) {
	it, ok := b.byID[id]
	return it.order, ok
}

// Len is the number of open orders in the book.
func (b *Book) Len() int { return len(b.byID) }

// Crossed returns every order that a tick at price crosses, in O(log n + k) for k results, and changes nothing. The crossed buys come
// first, highest limit first; then the crossed sells, lowest limit first; orders with the same limit keep insertion order (oldest
// first) on both sides. The slice is the caller's: changing it does not touch the book. An unknown symbol gives an empty slice.
func (b *Book) Crossed(symbol string, price int64) []Order {
	sb := b.symbols[symbol]
	if sb == nil {
		return []Order{}
	}
	out := []Order{}

	// Buys: limits >= price. The tree ascends by (limit, seq), so the ascending walk from the pivot gives limit ascending and, inside a
	// limit, seq ascending. The result wants limits descending with seq still ascending, so the runs of equal limits are put in reverse
	// order and each run is kept as it is (a plain reversal would also reverse the ties).
	var buys []Order
	sb.buys.AscendGreaterOrEqual(item{order: Order{LimitPrice: price}}, func(it item) bool {
		buys = append(buys, it.order)
		return true
	})
	for end := len(buys); end > 0; {
		start := end - 1
		for start > 0 && buys[start-1].LimitPrice == buys[end-1].LimitPrice {
			start--
		}
		out = append(out, buys[start:end]...)
		end = start
	}

	// Sells: limits <= price, ascending by (limit, seq), which is the wanted order.
	sb.sells.Ascend(func(it item) bool {
		if it.order.LimitPrice > price {
			return false
		}
		out = append(out, it.order)
		return true
	})
	return out
}
