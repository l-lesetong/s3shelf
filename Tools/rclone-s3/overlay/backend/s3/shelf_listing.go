package s3

import (
	"context"
	"path"
	"strings"

	"github.com/aws/aws-sdk-go-v2/service/s3/types"
	"github.com/rclone/rclone/fs"
	"github.com/rclone/rclone/fs/list"
)

// ShelfCanStreamCopy limits ordered listing to ordinary buckets with the same
// name encoding. S3 Express directory buckets do not promise key order.
func (f *Fs) ShelfCanStreamCopy(other fs.Fs) bool {
	peer, ok := other.(*Fs)
	return ok && f.opt.Enc == peer.opt.Enc && f.shelfCanList() && peer.shelfCanList()
}

func (f *Fs) shelfCanList() bool {
	return f.rootBucket != "" && !f.opt.DirectoryBucket && !strings.HasSuffix(f.rootBucket, "--x-s3") &&
		!f.opt.DirectoryMarkers && !f.opt.Versions && !f.opt.VersionAt.IsSet()
}

// ShelfCopyList streams the objects under the selected prefix in service
// order. The comparison key uses the original S3 byte order, which may differ
// from the ordering of rclone's escaped object names.
func (f *Fs) ShelfCopyList(ctx context.Context, emit func(string, fs.Object) error) error {
	bucket, directory := f.split("")
	err := f.list(ctx, listOpt{
		bucket: bucket, directory: directory, prefix: f.rootDirectory, recurse: true,
	}, func(remote string, object *types.Object, versionID *string, isDirectory bool) error {
		if isDirectory {
			return nil
		}
		key := f.opt.Enc.FromStandardPath(remote)
		if remote == "." || path.Clean(remote) != remote || strings.HasPrefix(remote, "/") || list.RemoteEscapesRoot(remote) {
			// Leave ambiguous paths to the directory walker.
			return emit("", nil)
		}
		entry, err := f.newObjectWithInfo(ctx, remote, object, versionID)
		if err != nil {
			return err
		}
		return emit(key, entry)
	})
	if err == nil {
		f.cache.MarkOK(bucket)
	}
	return err
}
