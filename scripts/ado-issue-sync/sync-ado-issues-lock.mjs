import { randomUUID } from "node:crypto";
import {
  lstatSync,
  mkdtempSync,
  readdirSync,
  renameSync,
  rmdirSync,
  unlinkSync,
  writeFileSync,
} from "node:fs";
import { join } from "node:path";

const ownerPattern = /^([1-9]\d*)-(\d{13})-[a-f0-9-]{36}$/;

function removeOwner(path, owner) {
  try {
    unlinkSync(join(path, owner));
  } catch (error) {
    if (error.code !== "ENOENT") throw error;
  }
  try {
    rmdirSync(path);
  } catch (error) {
    if (!["ENOENT", "ENOTEMPTY", "EEXIST"].includes(error.code)) throw error;
  }
}

export function acquireApplyLock(path) {
  const owner = [process.pid, Date.now(), randomUUID()].join("-");
  const candidate = mkdtempSync(path + ".owner-");
  let acquired = false;
  try {
    // Publish a populated directory so no other process sees a lock without its owner.
    writeFileSync(join(candidate, owner), "", { flag: "wx" });
    for (let attempt = 0; attempt < 5; attempt++) {
      const existing = lstatSync(path, { throwIfNoEntry: false });
      if (!existing) {
        try {
          renameSync(candidate, path);
          acquired = true;
          return () => removeOwner(path, owner);
        } catch (error) {
          if (
            !["EEXIST", "ENOTEMPTY", "ENOTDIR", "EPERM", "EACCES"].includes(
              error.code,
            )
          )
            throw error;
          continue;
        }
      }
      if (!existing.isDirectory() || existing.isSymbolicLink()) {
        throw new Error(
          "Cannot verify the owner of the old apply lock at " +
            path +
            ". Remove it manually only after confirming that no sync is running.",
        );
      }

      let owners;
      try {
        owners = readdirSync(path);
        if (!owners.length) {
          rmdirSync(path);
          continue;
        }
      } catch (error) {
        if (["ENOENT", "ENOTEMPTY", "EEXIST"].includes(error.code)) continue;
        throw error;
      }
      const match = owners.length === 1 && owners[0].match(ownerPattern);
      if (!match) {
        throw new Error(
          "Cannot verify the apply lock owner at " +
            path +
            ". Check whether a sync is running.",
        );
      }

      const pid = Number(match[1]);
      try {
        process.kill(pid, 0);
      } catch (error) {
        if (error.code === "ESRCH") {
          // Remove only this generation. An intervening new lock has a different owner file.
          removeOwner(path, owners[0]);
          continue;
        }
        if (error.code !== "EPERM") throw error;
      }
      throw new Error(
        "Another apply owns the lock at " +
          path +
          " (PID " +
          pid +
          ", acquired " +
          new Date(Number(match[2])).toISOString() +
          ").",
      );
    }
    throw new Error(
      "The local apply lock kept changing at " +
        path +
        ". Run the command again.",
    );
  } finally {
    if (!acquired) removeOwner(candidate, owner);
  }
}
