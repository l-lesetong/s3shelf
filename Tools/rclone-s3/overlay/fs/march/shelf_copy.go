package march

import (
	"context"
	"errors"
	"fmt"
	"os"
	"sync"
	"sync/atomic"

	"github.com/rclone/rclone/fs"
	"github.com/rclone/rclone/fs/accounting"
	"github.com/rclone/rclone/fs/filter"
	"github.com/rclone/rclone/fs/fserrors"
	"github.com/rclone/rclone/lib/transform"
)

type shelfCopyLister interface {
	ShelfCanStreamCopy(fs.Fs) bool
	ShelfCopyList(context.Context, func(string, fs.Object) error) error
}

type shelfCopyEntry struct {
	key    string
	object fs.Object
	err    error
}

var (
	errShelfCopyOrder = errors.New("object listing cannot be merged in S3 key order")
	shelfCopyFallback atomic.Bool
)

func (m *March) shelfCopy(ctx context.Context) (bool, error) {
	if os.Getenv("S3SHELF_STREAM_COPY") != "1" || shelfCopyFallback.Load() ||
		!m.NoProcessDstOnly || m.NoTraverse || m.NoCheckDest || len(m.transforms) != 0 ||
		m.Dir != "" || transform.Transforming(ctx) || !filter.GetConfig(ctx).InActive() {
		return false, nil
	}
	source, sourceOK := m.Fsrc.(shelfCopyLister)
	target, targetOK := m.Fdst.(shelfCopyLister)
	if !sourceOK || !targetOK || !source.ShelfCanStreamCopy(m.Fdst) {
		return false, nil
	}

	listingCtx, cancel := context.WithCancel(m.Ctx)
	var listings sync.WaitGroup
	defer func() {
		cancel()
		listings.Wait()
	}()
	startListing := func(lister shelfCopyLister, isSource bool) <-chan shelfCopyEntry {
		entries := make(chan shelfCopyEntry, 128)
		listings.Go(func() {
			defer close(entries)
			var previous string
			stats := accounting.Stats(ctx)
			err := lister.ShelfCopyList(listingCtx, func(key string, object fs.Object) error {
				if key == "" || (previous != "" && key <= previous) {
					return errShelfCopyOrder
				}
				previous = key
				stats.ShelfListed(isSource, 1)
				select {
				case <-listingCtx.Done():
					return listingCtx.Err()
				case entries <- shelfCopyEntry{key: key, object: object}:
					return nil
				}
			})
			if err != nil {
				select {
				case <-listingCtx.Done():
				case entries <- shelfCopyEntry{err: err}:
				}
			}
		})
		return entries
	}
	classify := func(side string, err error) error {
		if errors.Is(err, errShelfCopyOrder) {
			// rclone drains its transfer workers before retrying the job.
			// No destination-only object is deleted by either Copy attempt.
			shelfCopyFallback.Store(true)
			fs.Logf(nil, "s3Shelf: using directory listing for compatibility (%s)", side)
			return fserrors.RetryError(err)
		}
		return fmt.Errorf("error listing %s: %w", side, err)
	}

	sources := startListing(source, true)
	targets := startListing(target, false)
	var dst shelfCopyEntry
	targetEnded := false
	for src := range sources {
		if src.err != nil {
			return true, classify("source", src.err)
		}
		for !targetEnded && (dst.object == nil || dst.key < src.key) {
			var ok bool
			dst, ok = <-targets
			targetEnded = !ok
			if dst.err != nil {
				return true, classify("destination", dst.err)
			}
		}
		if dst.object != nil && dst.key == src.key {
			m.Callback.Match(ctx, dst.object, src.object)
		} else {
			m.Callback.SrcOnly(src.object)
		}
		if err := m.Ctx.Err(); err != nil {
			return true, err
		}
	}
	return true, m.Ctx.Err()
}
