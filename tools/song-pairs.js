// Labelled song pairs, most from real recommendations: an acceptance test for song deduplication (see DEV_PLAN.md).
// Each pair is [what it covers, song A, song B].
let id = 0;
const m = (min, sec) => (min * 60 + sec) * 1000;
const t = (source, title, artist, duration) => ({ source, id: String(++id), title, artist, art: '', duration: duration ?? null });
const Y = (a, b, d) => t('youtube', a, b, d), S = (a, b, d) => t('soundcloud', a, b, d), P = (a, b, d) => t('spotify', a, b, d);

const same = [
  ['screenshot: MV vs K-ICM upload', Y('BẠC PHẬN | ICM x JACK | OFFICIAL MV', 'ICM Entertainment', m(4, 52)), S('BẠC PHẬN | K-ICM ft. JACK', 'K-ICM', m(4, 9))],
  ['screenshot: reupload same length', S('Bạc Phận', 'chonlatot', m(4, 9)), S('BẠC PHẬN | K-ICM ft. JACK', 'K-ICM', m(4, 9))],
  ['screenshot: reupload vs MV (drift)', S('Bạc Phận', 'chonlatot', m(4, 9)), Y('BẠC PHẬN | ICM x JACK | OFFICIAL MV', 'ICM Entertainment', m(4, 40))],
  ['official on 3 services', P('Mơ', 'Vũ Cát Tường', m(3, 50)), Y('VŨ CÁT TƯỜNG - MƠ (Dreaming) | OFFICIAL', 'Vũ Cát Tường', m(4, 10))],
  ['artist spelled differently', Y('Đen - Bài Này Chill Phết ft. MIN (M/V)', 'Đen Vâu Official', m(4, 36)), S('Đen - Bài Này Chill Phết ft. MIN', 'denvau', m(4, 36))],
  ['title credit vs spotify', Y('Daft Punk - Get Lucky (Official Audio) ft. Pharrell Williams', 'Daft Punk', m(6, 9)), P('Get Lucky (feat. Pharrell Williams and Nile Rodgers)', 'Daft Punk, Pharrell Williams, Nile Rodgers', m(6, 9))],
  ['spotify remaster suffix', P('Dreams - 2004 Remaster', 'Fleetwood Mac', m(4, 17)), Y('Fleetwood Mac - Dreams (Official Music Video)', 'Fleetwood Mac', m(4, 20))],
  ['vevo vs spotify', Y('Adele - Hello (Official Music Video)', 'AdeleVEVO', m(6, 7)), P('Hello', 'Adele', m(4, 55))],
  ['no diacritics reupload', S('Bac Phan - Jack ft KICM', 'music4life', m(4, 10)), Y('BẠC PHẬN | ICM x JACK | OFFICIAL MV', 'ICM Entertainment', m(4, 52))],
  ['slowed reupload is the same song', S('Hồng Nhan (Slowed + Reverb)', 'Jack - J97', m(4, 30)), Y('Hồng Nhan | Jack - J97 | Official MV', 'Jack - J97', m(3, 12))],
  ['lyric-channel reupload', Y('Thiên Lý Ơi - Jack J97 (Lyrics)', 'Lyrics Vibes', m(5, 8)), S('THIÊN LÝ ƠI | JACK J97', 'HChong', m(5, 8))],
  ['real: artist suffix on one side', Y('Thế Thôi (That\'s all) - Hai Sam [ENG/CHN]', 'HaiSam', m(4, 7)), S('Thế Thôi - Hải Sâm', 'HiSam', m(4, 5))],
  ['real: third-party reupload, same length', P('Bên Trái', 'Kiên Trịnh', m(4, 2)), Y('BÊN TRÁI', 'Tàu ToniButter', m(4, 2))],
  ['real: reupload, no diacritics', P('Không cảm xúc', 'Hồ Quang Hiếu', m(3, 50)), S('Khong Cam Xuc - Ho Quang Hieu', 'Shin0.Ng', m(3, 49))],
  ['japanese title', Y('YOASOBI「アイドル」Official Music Video', 'Ayase / YOASOBI', m(3, 45)), P('アイドル', 'YOASOBI', m(3, 33))],
];
const different = [
  ['same artist, different songs', Y('Sơn Tùng M-TP - Lạc Trôi', 'chonlatot', m(4, 0)), Y('Sơn Tùng M-TP - Chúng Ta Của Hiện Tại', 'chonlatot', m(4, 1))],
  ['two real artists, same title', P('Hello', 'Adele', m(4, 55)), P('Hello', 'Lionel Richie', m(4, 11))],
  ['common title, unrelated uploads', S('Intro', 'beatsbyxyz', m(1, 30)), S('Intro', 'nguyenvana', m(2, 40))],
  ['remix is its own song', P('Từng Yêu (Huy PT Remix)', 'Đình Dũng, Huy PT', m(3, 30)), P('Từng Yêu', 'Đình Dũng', m(3, 30))],
  ['live is its own song', P('Chưa Bao Giờ - Live in DÀ LAT', 'Hà Anh Tuấn', m(5, 0)), P('Chưa Bao Giờ', 'Hà Anh Tuấn', m(5, 0))],
  ['cover is its own song', S('vì một câu nói (miannh & ngzbaoo cover)', 'minh anh', m(3, 0)), P('vì một câu nói', 'Original Artist', m(3, 0))],
  ['karaoke is its own song', Y('Bạc Phận - Karaoke Tone Nam', 'Kara TV', m(4, 9)), S('Bạc Phận', 'chonlatot', m(4, 9))],
  ['title word live is not a tag', P('Live Forever', 'Oasis', m(4, 36)), P('Forever', 'Chris Brown', m(4, 38))],
  ['different songs by the same artist, same channel', Y('Đen - Mười Năm ft. Ngọc Linh', 'Đen Vâu Official', m(4, 0)), Y('Đen - Đi Về Nhà', 'Đen Vâu Official', m(4, 0))],
  ['real: artist first, two songs (shared word)', S('(Original) Lạnh Thôi Đừng Mưa - Hải Sâm', 'HiSam', m(4, 17)), S('Thế Thôi - Hải Sâm', 'HiSam', m(4, 5))],
  ['real: artist first, chi/chinh', S('Thắng - Hình Trái Tim (với Vũ Thanh Vân)', 'Ngôn Nhất Chính', m(3, 55)), S('Thắng - Bút Chì Bạc', 'Bycelane', m(3, 6))],
  ['real: TV session recording', S('Xanh (bản thu ở chương trình Cuộc Hẹn Cuối Tuần)', 'Ngọt', m(5, 43)), Y('Ngọt - Xanh', 'Ngọt', m(4, 55))],
  ['real: chill version', Y('Đưa Nhau Đi Trốn (Chill Version)', 'Đen Vâu Official', m(4, 2)), S('Đưa Nhau Đi Trốn - Đen Ft. Linh Cáo', 'An', m(3, 13))],
  ['long-length conflict on a real artist', Y('Đi Về Nhà | Official Tour Film', 'Some Studio Official', m(45, 0)), P('Đi Về', 'Other Artist', m(3, 0))],
];

module.exports = { same, different };
