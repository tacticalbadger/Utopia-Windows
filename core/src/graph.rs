//! Lays a commit list out as a graph: which column each commit sits in and
//! which lines cross its row.

pub struct Commit {
    pub id: String,
    pub parents: Vec<String>,
}

/// One row of the graph. Each line is `[from column, from y, to column, to y,
/// colour]`, where y is 0 for the top of the row, 1 for the middle (where the
/// commit's dot sits) and 2 for the bottom.
#[derive(Debug, Clone, PartialEq)]
pub struct Row {
    pub col: u32,
    pub color: u32,
    pub lines: Vec<[u32; 5]>,
}

#[derive(Clone)]
struct Lane {
    target: String,
    color: u32,
}

/// `commits` must be ordered children before parents, as `git log` gives them.
pub fn layout(commits: &[Commit]) -> Vec<Row> {
    let mut lanes: Vec<Option<Lane>> = Vec::new();
    let mut next_color = 0u32;
    let mut rows = Vec::with_capacity(commits.len());

    for commit in commits {
        let mut lines: Vec<[u32; 5]> = Vec::new();
        let waiting: Vec<usize> = lanes
            .iter()
            .enumerate()
            .filter(|(_, l)| l.as_ref().map_or(false, |l| l.target == commit.id))
            .map(|(i, _)| i)
            .collect();

        let (col, color) = match waiting.first() {
            Some(&first) => (first, lanes[first].as_ref().unwrap().color),
            None => {
                let free = free_lane(&mut lanes);
                let color = next_color;
                next_color += 1;
                (free, color)
            }
        };

        // Lines arriving from the row above.
        for (i, lane) in lanes.iter().enumerate() {
            if let Some(lane) = lane {
                if lane.target == commit.id {
                    lines.push([i as u32, 0, col as u32, 1, lane.color]);
                } else {
                    lines.push([i as u32, 0, i as u32, 2, lane.color]);
                }
            }
        }
        for &i in &waiting {
            lanes[i] = None;
        }

        // Lines leaving for the parents.
        for (n, parent) in commit.parents.iter().enumerate() {
            let existing = lanes
                .iter()
                .position(|l| l.as_ref().map_or(false, |l| &l.target == parent));
            if let Some(k) = existing {
                let lane_color = lanes[k].as_ref().unwrap().color;
                lines.push([col as u32, 1, k as u32, 2, lane_color]);
                continue;
            }
            let (k, lane_color) = if n == 0 {
                (col, color)
            } else {
                let free = free_lane(&mut lanes);
                let c = next_color;
                next_color += 1;
                (free, c)
            };
            if k >= lanes.len() {
                lanes.resize(k + 1, None);
            }
            lanes[k] = Some(Lane { target: parent.clone(), color: lane_color });
            lines.push([col as u32, 1, k as u32, 2, lane_color]);
        }

        while matches!(lanes.last(), Some(None)) {
            lanes.pop();
        }
        rows.push(Row { col: col as u32, color, lines });
    }
    rows
}

fn free_lane(lanes: &mut Vec<Option<Lane>>) -> usize {
    match lanes.iter().position(|l| l.is_none()) {
        Some(i) => i,
        None => {
            lanes.push(None);
            lanes.len() - 1
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn c(id: &str, parents: &[&str]) -> Commit {
        Commit { id: id.into(), parents: parents.iter().map(|p| p.to_string()).collect() }
    }

    #[test]
    fn a_straight_history_stays_in_one_column() {
        let rows = layout(&[c("c", &["b"]), c("b", &["a"]), c("a", &[])]);
        assert!(rows.iter().all(|r| r.col == 0 && r.color == 0));
        assert_eq!(rows[0].lines, vec![[0, 1, 0, 2, 0]]);
        assert_eq!(rows[1].lines, vec![[0, 0, 0, 1, 0], [0, 1, 0, 2, 0]]);
        assert_eq!(rows[2].lines, vec![[0, 0, 0, 1, 0]]);
    }

    #[test]
    fn a_merge_opens_a_second_lane_and_closes_it() {
        // m merges f into the main line; both descend from a.
        let rows = layout(&[c("m", &["b", "f"]), c("b", &["a"]), c("f", &["a"]), c("a", &[])]);
        assert_eq!(rows[0].col, 0);
        assert_eq!(rows[0].lines, vec![[0, 1, 0, 2, 0], [0, 1, 1, 2, 1]]);
        // b continues in column 0 while f's lane passes straight through.
        assert_eq!(rows[1].col, 0);
        assert!(rows[1].lines.contains(&[1, 0, 1, 2, 1]));
        // f sits in column 1 and joins a's lane in column 0.
        assert_eq!(rows[2].col, 1);
        assert!(rows[2].lines.contains(&[1, 1, 0, 2, 0]));
        // a receives one line only, in column 0.
        assert_eq!(rows[3].col, 0);
        assert_eq!(rows[3].lines, vec![[0, 0, 0, 1, 0]]);
    }

    #[test]
    fn two_branch_tips_get_their_own_columns_and_colours() {
        let rows = layout(&[c("x", &["a"]), c("y", &["a"]), c("a", &[])]);
        assert_eq!((rows[0].col, rows[0].color), (0, 0));
        assert_eq!((rows[1].col, rows[1].color), (1, 1));
        assert_eq!(rows[2].col, 0);
        // y joins the lane already heading for a.
        assert!(rows[1].lines.contains(&[1, 1, 0, 2, 0]));
    }
}
