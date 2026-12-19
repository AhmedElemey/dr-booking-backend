using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddGovernoratesAndCities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "city_id",
                table: "clinics",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "governorate_id",
                table: "clinics",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "governorates",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    name_ar = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    name_en = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_governorates", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "cities",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    governorate_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name_ar = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    name_en = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_cities", x => x.id);
                    table.ForeignKey(
                        name: "fk_cities_governorates_governorate_id",
                        column: x => x.governorate_id,
                        principalTable: "governorates",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_clinics_city_id",
                table: "clinics",
                column: "city_id");

            migrationBuilder.CreateIndex(
                name: "ix_clinics_governorate_id",
                table: "clinics",
                column: "governorate_id");

            migrationBuilder.CreateIndex(
                name: "ix_cities_governorate_id_name_en",
                table: "cities",
                columns: new[] { "governorate_id", "name_en" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_governorates_code",
                table: "governorates",
                column: "code",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_clinics_cities_city_id",
                table: "clinics",
                column: "city_id",
                principalTable: "cities",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_clinics_governorates_governorate_id",
                table: "clinics",
                column: "governorate_id",
                principalTable: "governorates",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            // The platform's place list ships with the platform: all 27 governorates of Egypt and the cities and markaz
            // inside each one, in the official order, with both names. From here on the console adds and corrects them
            // (item 13); a town is a row, not a deployment. The ids are derived from the codes below, so this seed is the
            // same in every environment.
            migrationBuilder.Sql(
                """
                INSERT INTO governorates (id, code, name_ar, name_en, sort_order, is_active) VALUES
                    ('683c528c-e392-5db6-8c22-1659c3f4a918', 'cairo', 'القاهرة', 'Cairo', 1, true),
                    ('3d1d65ff-2ebb-5002-9b87-07198c8da872', 'giza', 'الجيزة', 'Giza', 2, true),
                    ('1e0c3a4b-94f6-5bf5-88ed-56b5191d189a', 'alexandria', 'الإسكندرية', 'Alexandria', 3, true),
                    ('9e8f5937-c57d-5154-8fa3-503aaa522bdc', 'qalyubia', 'القليوبية', 'Qalyubia', 4, true),
                    ('1c3a391d-fe08-552d-9d90-1dc15758d8e7', 'port-said', 'بورسعيد', 'Port Said', 5, true),
                    ('587a930d-d62e-5ff7-80f4-228bdf8a852d', 'suez', 'السويس', 'Suez', 6, true),
                    ('26ef223b-8db4-5e36-b91d-c173dcd3d8a7', 'ismailia', 'الإسماعيلية', 'Ismailia', 7, true),
                    ('391cd551-0994-5e0e-b2e2-36eb096a3a1d', 'kafr-el-sheikh', 'كفر الشيخ', 'Kafr El Sheikh', 8, true),
                    ('529cf101-756a-5619-a8ea-44ee15c88584', 'beheira', 'البحيرة', 'Beheira', 9, true),
                    ('c7f79289-84ba-5942-85f5-d961aa6780a5', 'gharbia', 'الغربية', 'Gharbia', 10, true),
                    ('53e7557f-baa1-528a-9e3b-b07f743e0b04', 'menoufia', 'المنوفية', 'Menoufia', 11, true),
                    ('784706cc-4445-584a-8126-b11ae4f173ed', 'dakahlia', 'الدقهلية', 'Dakahlia', 12, true),
                    ('197e3836-0e27-587e-86bf-7eb9a6f1b131', 'damietta', 'دمياط', 'Damietta', 13, true),
                    ('4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'sharqia', 'الشرقية', 'Sharqia', 14, true),
                    ('38d4d987-856d-5abd-b665-761605fce372', 'beni-suef', 'بني سويف', 'Beni Suef', 15, true),
                    ('8c32b8b5-e3fc-5f56-afe1-3d1a4034be90', 'fayoum', 'الفيوم', 'Fayoum', 16, true),
                    ('3e4c740c-2e8a-5c0b-a71b-1339972d12cc', 'minya', 'المنيا', 'Minya', 17, true),
                    ('0c29fffd-e0ba-50a2-a34a-5ac0a6562295', 'asyut', 'أسيوط', 'Asyut', 18, true),
                    ('5049355b-b04c-5584-b69d-f35b037b63a6', 'sohag', 'سوهاج', 'Sohag', 19, true),
                    ('3972ee2b-a791-5291-8f52-7511ef891b52', 'qena', 'قنا', 'Qena', 20, true),
                    ('db6b2790-49d0-56eb-82ee-01b2389d2653', 'aswan', 'أسوان', 'Aswan', 21, true),
                    ('60c6fe78-8a51-57c1-8b5f-70c86a1fe1ff', 'luxor', 'الأقصر', 'Luxor', 22, true),
                    ('a012f2cf-639f-5ea6-a8b1-7e7e0af871b8', 'red-sea', 'البحر الأحمر', 'Red Sea', 23, true),
                    ('73841d0e-da54-5db5-a7f8-e60b8aaaa547', 'new-valley', 'الوادي الجديد', 'New Valley', 24, true),
                    ('013d0b28-c4d1-5b24-81f7-23a039921347', 'matrouh', 'مطروح', 'Matrouh', 25, true),
                    ('0e3608a2-6636-5515-a7c6-90a4234dc7a7', 'north-sinai', 'شمال سيناء', 'North Sinai', 26, true),
                    ('8b7f95f9-fdaf-5934-a39b-1c6b3caa8c9e', 'south-sinai', 'جنوب سيناء', 'South Sinai', 27, true);

                INSERT INTO cities (id, governorate_id, name_ar, name_en, sort_order, is_active) VALUES
                    ('374bdeab-1586-5c18-b888-5edbb1e1c719', '683c528c-e392-5db6-8c22-1659c3f4a918', 'القاهرة', 'Cairo', 1, true),
                    ('a9bcf620-a37a-5704-aae7-169cb1e1bc5b', '683c528c-e392-5db6-8c22-1659c3f4a918', 'مدينة نصر', 'Nasr City', 2, true),
                    ('34bcaf6c-21c8-5f73-837f-a1751f10d367', '683c528c-e392-5db6-8c22-1659c3f4a918', 'مصر الجديدة', 'Heliopolis', 3, true),
                    ('736f0b3b-54d8-5dcf-a6f6-4dac309bb062', '683c528c-e392-5db6-8c22-1659c3f4a918', 'المعادي', 'Maadi', 4, true),
                    ('322d5498-b9a0-5573-9912-58fbd3640a7c', '683c528c-e392-5db6-8c22-1659c3f4a918', 'حلوان', 'Helwan', 5, true),
                    ('6f54b5a8-24af-57f9-a02a-5196ac5ddeab', '683c528c-e392-5db6-8c22-1659c3f4a918', 'القاهرة الجديدة', 'New Cairo', 6, true),
                    ('1bcc32b0-b2d6-5186-ac86-234c4899181e', '683c528c-e392-5db6-8c22-1659c3f4a918', 'شبرا', 'Shubra', 7, true),
                    ('b38f3157-de6f-5ca5-867b-599dbb60c432', '683c528c-e392-5db6-8c22-1659c3f4a918', 'المرج', 'El Marg', 8, true),
                    ('60560840-0d86-52e8-aa7a-cbb1c88ec41b', '683c528c-e392-5db6-8c22-1659c3f4a918', 'المقطم', 'Mokattam', 9, true),
                    ('4cdab809-7836-5ca9-978e-cda8a6e4f16d', '683c528c-e392-5db6-8c22-1659c3f4a918', 'عين شمس', 'Ain Shams', 10, true),
                    ('ecd37377-ad06-5f31-890b-cd7d59b4663e', '683c528c-e392-5db6-8c22-1659c3f4a918', 'الزيتون', 'El Zeitoun', 11, true),
                    ('a9194a5a-371e-50c4-b1ca-28f9ee83947f', '683c528c-e392-5db6-8c22-1659c3f4a918', 'السيدة زينب', 'Sayeda Zeinab', 12, true),
                    ('74298c30-847e-5b40-842a-154cd721bfb9', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'الجيزة', 'Giza', 1, true),
                    ('ca2cf13f-15fb-56a1-b5ed-78fb444a9f3e', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'الهرم', 'Haram', 2, true),
                    ('6819dd03-1b16-5909-822b-db8c9d34198c', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'فيصل', 'Faisal', 3, true),
                    ('260a3be3-d0f5-56e9-a700-08681da7795c', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'الدقي', 'Dokki', 4, true),
                    ('80b64f8d-389a-5f3d-90d2-fb76cd1a8cb1', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'المهندسين', 'Mohandessin', 5, true),
                    ('54e957ac-742c-58d8-8238-76dfa17493d0', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'العجوزة', 'Agouza', 6, true),
                    ('5e93a374-0b7e-52f6-a82b-6b3535ddbc25', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'إمبابة', 'Imbaba', 7, true),
                    ('5929cd30-698d-554a-935b-4f8fb06a5d97', '3d1d65ff-2ebb-5002-9b87-07198c8da872', '6 أكتوبر', '6th of October', 8, true),
                    ('80d62b94-b2f5-5f0a-a0ec-4e200e3c8b7e', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'الشيخ زايد', 'Sheikh Zayed', 9, true),
                    ('ea3b958c-4733-520b-99a3-b79643e7772d', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'الحوامدية', 'Hawamdeya', 10, true),
                    ('ed7d76a8-72ff-574c-a82d-5648efb10683', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'البدرشين', 'Badrashein', 11, true),
                    ('56c478cd-bee8-53aa-9e57-ddfa43dd727c', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'الصف', 'Saf', 12, true),
                    ('e6397d1e-6d2b-540b-b2cd-74e038a5eb12', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'أطفيح', 'Atfih', 13, true),
                    ('19432e17-260b-54bb-9d76-6ae19f7050a7', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'العياط', 'Ayat', 14, true),
                    ('1d801572-c934-599f-b958-b3d1e7b95372', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'منشأة القناطر', 'Manshiyat Al Qanater', 15, true),
                    ('fe95b312-e8e0-5a8e-8e44-a73226168443', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'أوسيم', 'Awsim', 16, true),
                    ('4cc78045-5ac0-557b-b839-c228d2063912', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'كرداسة', 'Kerdasa', 17, true),
                    ('07286fce-7c70-5fd8-bc76-f2ee89064c03', '3d1d65ff-2ebb-5002-9b87-07198c8da872', 'أبو النمرس', 'Abu Nomros', 18, true),
                    ('aa97e30d-e918-5257-8907-620ed0eb7d8f', '1e0c3a4b-94f6-5bf5-88ed-56b5191d189a', 'الإسكندرية', 'Alexandria', 1, true),
                    ('4023dfd8-b76f-58da-b668-e142aabf3acc', '1e0c3a4b-94f6-5bf5-88ed-56b5191d189a', 'المنتزه', 'Montazah', 2, true),
                    ('f3958f7c-cd39-5666-af17-90486136591f', '1e0c3a4b-94f6-5bf5-88ed-56b5191d189a', 'سيدي جابر', 'Sidi Gaber', 3, true),
                    ('39a9a418-4c6b-51e8-b83a-2ed513f6461e', '1e0c3a4b-94f6-5bf5-88ed-56b5191d189a', 'العجمي', 'Agami', 4, true),
                    ('50d6a815-174f-5848-b1f3-5304e29cbbb4', '1e0c3a4b-94f6-5bf5-88ed-56b5191d189a', 'العامرية', 'Amreya', 5, true),
                    ('3cbd331e-e96f-584a-b0db-07325c7dbcdd', '1e0c3a4b-94f6-5bf5-88ed-56b5191d189a', 'برج العرب', 'Borg El Arab', 6, true),
                    ('6c5ef7c2-94a4-55d8-bbef-5ba327e8d323', '1e0c3a4b-94f6-5bf5-88ed-56b5191d189a', 'الدخيلة', 'Dekheila', 7, true),
                    ('78bf9df5-7a5a-5808-ab36-163e6e964d14', '1e0c3a4b-94f6-5bf5-88ed-56b5191d189a', 'أبو قير', 'Abu Qir', 8, true),
                    ('c38ddfc2-4971-5053-969f-59ac77d7bcdc', '1e0c3a4b-94f6-5bf5-88ed-56b5191d189a', 'كرموز', 'Karmouz', 9, true),
                    ('a0dc8e04-95f1-574a-ac77-bb03ecc10c40', '1e0c3a4b-94f6-5bf5-88ed-56b5191d189a', 'محرم بك', 'Moharam Bek', 10, true),
                    ('1ab82a43-4972-5f9c-993b-849cea701fde', '9e8f5937-c57d-5154-8fa3-503aaa522bdc', 'بنها', 'Banha', 1, true),
                    ('7c460ded-6543-5cbe-971b-8ff4936408ab', '9e8f5937-c57d-5154-8fa3-503aaa522bdc', 'شبرا الخيمة', 'Shubra El Kheima', 2, true),
                    ('d12343d8-710a-5585-a07d-7bb3843b7e10', '9e8f5937-c57d-5154-8fa3-503aaa522bdc', 'القناطر الخيرية', 'El Qanater El Khayreya', 3, true),
                    ('c7f102ae-bdfa-5262-afbe-e6022624679e', '9e8f5937-c57d-5154-8fa3-503aaa522bdc', 'قليوب', 'Qalyub', 4, true),
                    ('d9c994c9-1a49-50bb-b02d-95c4b31ce4db', '9e8f5937-c57d-5154-8fa3-503aaa522bdc', 'الخانكة', 'El Khanka', 5, true),
                    ('788c71bb-3f74-5df2-bf69-7da9ff0fcc94', '9e8f5937-c57d-5154-8fa3-503aaa522bdc', 'كفر شكر', 'Kafr Shukr', 6, true),
                    ('f4c08cfb-1ddb-5a3d-a0ea-996330f3bf35', '9e8f5937-c57d-5154-8fa3-503aaa522bdc', 'طوخ', 'Toukh', 7, true),
                    ('04fdf7f2-0135-5fe9-99a0-94c75dd986b7', '9e8f5937-c57d-5154-8fa3-503aaa522bdc', 'شبين القناطر', 'Shebin El Qanater', 8, true),
                    ('a6ef660e-6c6a-5536-b4e4-127db09ddcb0', '9e8f5937-c57d-5154-8fa3-503aaa522bdc', 'قها', 'Qaha', 9, true),
                    ('437e16d1-e18a-574b-87dd-07428b1c923f', '1c3a391d-fe08-552d-9d90-1dc15758d8e7', 'بورسعيد', 'Port Said', 1, true),
                    ('9efb7395-bc83-500c-b933-fd92d707156c', '1c3a391d-fe08-552d-9d90-1dc15758d8e7', 'بورفؤاد', 'Port Fouad', 2, true),
                    ('fe2e2ec1-7b8d-5a5f-b4f7-c5aa19296926', '1c3a391d-fe08-552d-9d90-1dc15758d8e7', 'المناخ', 'El Manakh', 3, true),
                    ('348a2e68-9068-5840-acaf-8b5896ce6292', '1c3a391d-fe08-552d-9d90-1dc15758d8e7', 'الزهور', 'El Zohour', 4, true),
                    ('c170172c-5eb5-5ee2-ad2c-df2d0783d08c', '1c3a391d-fe08-552d-9d90-1dc15758d8e7', 'الشرق', 'El Sharq', 5, true),
                    ('768181aa-a24e-5eee-b82e-3776be2c0f61', '1c3a391d-fe08-552d-9d90-1dc15758d8e7', 'الضواحي', 'El Dawahi', 6, true),
                    ('653d64d8-c629-5008-8f39-fa75e1a9d1d2', '1c3a391d-fe08-552d-9d90-1dc15758d8e7', 'الجنوب', 'El Ganoub', 7, true),
                    ('3eefdcfb-13d5-5c91-89d6-360105511ef5', '587a930d-d62e-5ff7-80f4-228bdf8a852d', 'السويس', 'Suez', 1, true),
                    ('81176193-8a0e-5a5a-9f3f-243f783d6f5f', '587a930d-d62e-5ff7-80f4-228bdf8a852d', 'الأربعين', 'El Arbaaeen', 2, true),
                    ('5383ae24-bcd7-5794-be1c-76f1277ad557', '587a930d-d62e-5ff7-80f4-228bdf8a852d', 'عتاقة', 'Ataqa', 3, true),
                    ('e96df9ff-2c73-5bdc-b6c8-ee3d4590200d', '587a930d-d62e-5ff7-80f4-228bdf8a852d', 'فيصل', 'Faisal', 4, true),
                    ('bd4237a8-e583-516a-a2ce-957254656b51', '587a930d-d62e-5ff7-80f4-228bdf8a852d', 'الجناين', 'El Ganayen', 5, true),
                    ('fda6679d-3b12-5d90-8684-53b25332767b', '26ef223b-8db4-5e36-b91d-c173dcd3d8a7', 'الإسماعيلية', 'Ismailia', 1, true),
                    ('73ded53c-3f6d-5b69-9920-cb49f3177ae3', '26ef223b-8db4-5e36-b91d-c173dcd3d8a7', 'فايد', 'Fayed', 2, true),
                    ('d4cbe1ac-8d0b-5401-b9d2-5e54534fc0b9', '26ef223b-8db4-5e36-b91d-c173dcd3d8a7', 'القنطرة شرق', 'Qantara East', 3, true),
                    ('aad4c529-c31f-5aa3-b5e6-79ae804ead01', '26ef223b-8db4-5e36-b91d-c173dcd3d8a7', 'القنطرة غرب', 'Qantara West', 4, true),
                    ('dae30d8f-bc17-5cdf-acf6-d18522a47222', '26ef223b-8db4-5e36-b91d-c173dcd3d8a7', 'أبو صوير', 'Abu Suweir', 5, true),
                    ('f0b4347f-b2e9-5711-8533-a8cb2bfe50f7', '26ef223b-8db4-5e36-b91d-c173dcd3d8a7', 'التل الكبير', 'El Tal El Kebir', 6, true),
                    ('2df03eab-cf58-505c-8a0c-5fb12bc08a64', '26ef223b-8db4-5e36-b91d-c173dcd3d8a7', 'القصاصين', 'El Qassasin', 7, true),
                    ('0972d614-c0e9-5ca5-bcd2-44bf5e21324e', '391cd551-0994-5e0e-b2e2-36eb096a3a1d', 'كفر الشيخ', 'Kafr El Sheikh', 1, true),
                    ('5c3b9cab-c5d8-58ef-a576-9830c5f5ef60', '391cd551-0994-5e0e-b2e2-36eb096a3a1d', 'دسوق', 'Desouk', 2, true),
                    ('afc7ee3a-4368-556e-b960-94c9c77b11f0', '391cd551-0994-5e0e-b2e2-36eb096a3a1d', 'فوه', 'Fuwwah', 3, true),
                    ('04ee85ff-e3eb-5f63-a761-cd8dc3bacd97', '391cd551-0994-5e0e-b2e2-36eb096a3a1d', 'مطوبس', 'Motobas', 4, true),
                    ('4b14cff9-731b-5d37-b781-6097033ff643', '391cd551-0994-5e0e-b2e2-36eb096a3a1d', 'سيدي سالم', 'Sidi Salem', 5, true),
                    ('eb35f88c-1f19-512a-a25c-540129e64806', '391cd551-0994-5e0e-b2e2-36eb096a3a1d', 'قلين', 'Qallin', 6, true),
                    ('baef973a-0918-5da3-9e20-e13b5f5edece', '391cd551-0994-5e0e-b2e2-36eb096a3a1d', 'بيلا', 'Bella', 7, true),
                    ('1b89c020-c0fd-5382-8c9a-a20a3b304b3b', '391cd551-0994-5e0e-b2e2-36eb096a3a1d', 'الرياض', 'El Riyadh', 8, true),
                    ('c0e05049-e67c-5ab1-b464-cedf555e0c7e', '391cd551-0994-5e0e-b2e2-36eb096a3a1d', 'الحامول', 'El Hamoul', 9, true),
                    ('61415a4b-9cbb-5ee6-8dc3-597f98789a73', '391cd551-0994-5e0e-b2e2-36eb096a3a1d', 'البرلس', 'Burullus', 10, true),
                    ('b8cc7f52-ce48-5901-8285-e0f925f789f6', '529cf101-756a-5619-a8ea-44ee15c88584', 'دمنهور', 'Damanhour', 1, true),
                    ('79a6fb1f-27ac-59ba-9f94-c87363fec517', '529cf101-756a-5619-a8ea-44ee15c88584', 'كفر الدوار', 'Kafr El Dawwar', 2, true),
                    ('de85b203-7fb0-536e-a04f-6d7ed03b408c', '529cf101-756a-5619-a8ea-44ee15c88584', 'رشيد', 'Rashid', 3, true),
                    ('cb11b6a8-b7ce-5f0b-a8ba-e9146f6d380d', '529cf101-756a-5619-a8ea-44ee15c88584', 'إيتاي البارود', 'Itay El Barud', 4, true),
                    ('38008618-6c92-5477-9ea5-6737027a7f4b', '529cf101-756a-5619-a8ea-44ee15c88584', 'أبو حمص', 'Abu Homs', 5, true),
                    ('8cf67b6d-9a28-50a2-ac78-cf48e5e66874', '529cf101-756a-5619-a8ea-44ee15c88584', 'الدلنجات', 'El Delengat', 6, true),
                    ('212a53e5-a366-570c-880a-7f8e97c2797c', '529cf101-756a-5619-a8ea-44ee15c88584', 'إدكو', 'Edko', 7, true),
                    ('cc0d30d4-6d57-5b31-a122-e98912cd9acf', '529cf101-756a-5619-a8ea-44ee15c88584', 'المحمودية', 'El Mahmoudiya', 8, true),
                    ('e0fe3dc3-3e9e-5474-b0b8-862f52f921ea', '529cf101-756a-5619-a8ea-44ee15c88584', 'حوش عيسى', 'Hosh Eissa', 9, true),
                    ('e8062c6b-3f08-5af6-b19c-3eb31931d0be', '529cf101-756a-5619-a8ea-44ee15c88584', 'أبو المطامير', 'Abu El Matamir', 10, true),
                    ('6171289b-1672-5489-a575-bba95266c703', '529cf101-756a-5619-a8ea-44ee15c88584', 'شبراخيت', 'Shubrakhit', 11, true),
                    ('e18bfbf9-f3bd-5419-a22d-1ece53e594da', '529cf101-756a-5619-a8ea-44ee15c88584', 'الرحمانية', 'El Rahmaniya', 12, true),
                    ('8d143dc0-8568-5965-a38b-f87e0135fc5b', '529cf101-756a-5619-a8ea-44ee15c88584', 'وادي النطرون', 'Wadi El Natrun', 13, true),
                    ('87c921d1-e3f5-54fc-a081-c0bdfbe197b3', '529cf101-756a-5619-a8ea-44ee15c88584', 'بدر', 'Badr', 14, true),
                    ('a2ba208e-e2e8-55a0-a241-17ce20289dd3', '529cf101-756a-5619-a8ea-44ee15c88584', 'النوبارية', 'El Nubariya', 15, true),
                    ('698b51c2-5795-56bb-bdc8-b99e3ce05887', 'c7f79289-84ba-5942-85f5-d961aa6780a5', 'طنطا', 'Tanta', 1, true),
                    ('28b1d2fe-8f9e-5b4f-b472-b7f6ecbc65a7', 'c7f79289-84ba-5942-85f5-d961aa6780a5', 'المحلة الكبرى', 'El Mahalla El Kubra', 2, true),
                    ('6406c572-e5ec-536b-bf65-181ceac2ce3c', 'c7f79289-84ba-5942-85f5-d961aa6780a5', 'كفر الزيات', 'Kafr El Zayat', 3, true),
                    ('639f747f-919b-53b2-9eb3-ce33479a9a4c', 'c7f79289-84ba-5942-85f5-d961aa6780a5', 'زفتى', 'Zefta', 4, true),
                    ('2d7f38ea-ccdc-5435-ae22-e862aa432e65', 'c7f79289-84ba-5942-85f5-d961aa6780a5', 'السنطة', 'El Santa', 5, true),
                    ('3ab78225-a9b0-5d9d-ab2e-61771b2488c8', 'c7f79289-84ba-5942-85f5-d961aa6780a5', 'بسيون', 'Basyoun', 6, true),
                    ('242d9da3-d53d-55f9-864c-3026058aa55d', 'c7f79289-84ba-5942-85f5-d961aa6780a5', 'سمنود', 'Samannoud', 7, true),
                    ('12f47111-171b-5081-be42-4442ee883235', 'c7f79289-84ba-5942-85f5-d961aa6780a5', 'قطور', 'Qutour', 8, true),
                    ('df817f14-392b-54a0-bc6e-bc58958b7995', '53e7557f-baa1-528a-9e3b-b07f743e0b04', 'شبين الكوم', 'Shebin El Kom', 1, true),
                    ('5cf7b2df-65f2-53dd-8586-1a85029b7abc', '53e7557f-baa1-528a-9e3b-b07f743e0b04', 'منوف', 'Menouf', 2, true),
                    ('9fdbe824-f6eb-56b0-84e8-c56ab86e2a5f', '53e7557f-baa1-528a-9e3b-b07f743e0b04', 'أشمون', 'Ashmoun', 3, true),
                    ('4c382a00-fdb4-512b-972c-5c8175dcb7ac', '53e7557f-baa1-528a-9e3b-b07f743e0b04', 'الباجور', 'El Bagour', 4, true),
                    ('6f77c063-cd60-57ff-9777-572022b49ee5', '53e7557f-baa1-528a-9e3b-b07f743e0b04', 'قويسنا', 'Quesna', 5, true),
                    ('b7434fc5-29f9-5ccf-b8c2-99fc1f27d157', '53e7557f-baa1-528a-9e3b-b07f743e0b04', 'بركة السبع', 'Berket El Sabe', 6, true),
                    ('87e0b10b-828a-5ede-b6fb-f0836a9b9b80', '53e7557f-baa1-528a-9e3b-b07f743e0b04', 'تلا', 'Tala', 7, true),
                    ('d99b1de5-04ca-568b-999d-78aaccb5b744', '53e7557f-baa1-528a-9e3b-b07f743e0b04', 'الشهداء', 'El Shohada', 8, true),
                    ('78650d75-db24-5e72-b83e-1acd80183c5a', '53e7557f-baa1-528a-9e3b-b07f743e0b04', 'سرس الليان', 'Sers El Layan', 9, true),
                    ('8675a240-ab5d-576a-9542-ae6e1244786a', '784706cc-4445-584a-8126-b11ae4f173ed', 'المنصورة', 'Mansoura', 1, true),
                    ('af9ab5a1-3fcb-5281-b9ad-200bec07fa86', '784706cc-4445-584a-8126-b11ae4f173ed', 'طلخا', 'Talkha', 2, true),
                    ('ea5b8107-8ed7-5855-9061-cca5d58bb572', '784706cc-4445-584a-8126-b11ae4f173ed', 'ميت غمر', 'Mit Ghamr', 3, true),
                    ('c4982e1c-116e-55a9-8b98-cef90cbbbff3', '784706cc-4445-584a-8126-b11ae4f173ed', 'دكرنس', 'Dekernes', 4, true),
                    ('f3166f13-6162-576c-acbb-227d62fe0d30', '784706cc-4445-584a-8126-b11ae4f173ed', 'أجا', 'Aga', 5, true),
                    ('738e218d-e910-5f7f-a3e2-9745edbca96a', '784706cc-4445-584a-8126-b11ae4f173ed', 'المنزلة', 'El Manzala', 6, true),
                    ('6b987f86-5336-5356-9991-32f64cae99a8', '784706cc-4445-584a-8126-b11ae4f173ed', 'بلقاس', 'Belqas', 7, true),
                    ('2a58df6d-5111-5006-b9e0-8f05f4449816', '784706cc-4445-584a-8126-b11ae4f173ed', 'شربين', 'Sherbin', 8, true),
                    ('553a0b50-43e9-5ba7-89f2-29dddadae19f', '784706cc-4445-584a-8126-b11ae4f173ed', 'تمي الأمديد', 'Tammy El Amdid', 9, true),
                    ('2dd48011-d3e9-5979-89c0-3eb19672b66c', '784706cc-4445-584a-8126-b11ae4f173ed', 'السنبلاوين', 'Sinbillawin', 10, true),
                    ('c476ff9c-aa28-590a-92cc-fba0e5884aa2', '784706cc-4445-584a-8126-b11ae4f173ed', 'الجمالية', 'El Gamaliya', 11, true),
                    ('53177160-3837-5033-941a-6682553665f9', '784706cc-4445-584a-8126-b11ae4f173ed', 'بني عبيد', 'Beni Ebeid', 12, true),
                    ('3f6411c9-2487-5d7f-89ff-1b795a913590', '784706cc-4445-584a-8126-b11ae4f173ed', 'نبروه', 'Nabroh', 13, true),
                    ('a54ded83-6fe0-5594-9da4-bad802e921fd', '784706cc-4445-584a-8126-b11ae4f173ed', 'محلة دمنة', 'Mahallat Damana', 14, true),
                    ('6e5abc43-4fc0-5c4c-b56f-3cd7a2e83f02', '784706cc-4445-584a-8126-b11ae4f173ed', 'جمصة', 'Gamasa', 15, true),
                    ('877cdee3-1bfe-5cf0-93ce-bd1d2107bd93', '784706cc-4445-584a-8126-b11ae4f173ed', 'ميت سلسيل', 'Mit Salsil', 16, true),
                    ('41c62577-0036-5409-b253-de9b0565899a', '784706cc-4445-584a-8126-b11ae4f173ed', 'منية النصر', 'Minyat El Nasr', 17, true),
                    ('b85c241f-6fda-5e40-bd0f-c2e80c3a0b7b', '197e3836-0e27-587e-86bf-7eb9a6f1b131', 'دمياط', 'Damietta', 1, true),
                    ('b9ffa95e-97c6-580a-ae1d-03fdee689787', '197e3836-0e27-587e-86bf-7eb9a6f1b131', 'رأس البر', 'Ras El Bar', 2, true),
                    ('2b01f90a-c3e0-5027-bd8b-5cc3e2aeae1d', '197e3836-0e27-587e-86bf-7eb9a6f1b131', 'فارسكور', 'Faraskour', 3, true),
                    ('ecf73702-8037-5beb-9c06-78ff596762ab', '197e3836-0e27-587e-86bf-7eb9a6f1b131', 'كفر سعد', 'Kafr Saad', 4, true),
                    ('af89ae4f-e848-554d-bd82-5ff1c24e9e7e', '197e3836-0e27-587e-86bf-7eb9a6f1b131', 'الزرقا', 'El Zarqa', 5, true),
                    ('de5dff45-b344-5bdf-ad3f-4a8f11c7aae5', '197e3836-0e27-587e-86bf-7eb9a6f1b131', 'كفر البطيخ', 'Kafr El Battikh', 6, true),
                    ('c5d7d726-eef4-5b03-bb1e-e171df763ff9', '197e3836-0e27-587e-86bf-7eb9a6f1b131', 'ميت أبو غالب', 'Mit Abu Ghaleb', 7, true),
                    ('4e315694-146b-5a69-8d21-d86573ce135b', '197e3836-0e27-587e-86bf-7eb9a6f1b131', 'دمياط الجديدة', 'New Damietta', 8, true),
                    ('82d8e40e-0937-5a97-b428-3b48c48c32f9', '197e3836-0e27-587e-86bf-7eb9a6f1b131', 'الروضة', 'El Rawda', 9, true),
                    ('40abc840-f840-5a91-a895-c676f5c02b30', '197e3836-0e27-587e-86bf-7eb9a6f1b131', 'السرور', 'El Sarw', 10, true),
                    ('28e9d042-f90d-5016-988b-cdd81e364c12', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'الزقازيق', 'Zagazig', 1, true),
                    ('77e2652d-848a-5f03-8cb7-1a1dc4b17dea', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'بلبيس', 'Belbeis', 2, true),
                    ('9b975995-40c0-58d7-bd99-ccc8d7b5610f', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'منيا القمح', 'Minya El Qamh', 3, true),
                    ('a092bd34-b9fc-527b-ad9a-c4587a24fb94', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'أبو حماد', 'Abu Hammad', 4, true),
                    ('5f46c4a8-31e9-5698-a8d7-f117738085e7', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'فاقوس', 'Faqous', 5, true),
                    ('3541d844-733a-5e98-a3b7-1a6512e8ff03', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'كفر صقر', 'Kafr Saqr', 6, true),
                    ('e6f8d56b-115f-567a-8657-5e851812418d', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'أولاد صقر', 'Awlad Saqr', 7, true),
                    ('7d1e45f7-e379-55cc-95b7-a99efff98ac4', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'ههيا', 'Hihya', 8, true),
                    ('856080f1-160c-5fda-bb63-01bb294b21f3', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'أبو كبير', 'Abu Kebir', 9, true),
                    ('c5ac1ebd-fc10-5753-b9c9-a45581191538', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'ديرب نجم', 'Diarb Negm', 10, true),
                    ('2e3d08aa-9386-5f8c-af37-85dee3b86bd3', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'الحسينية', 'El Husseiniya', 11, true),
                    ('0491aeea-aacf-5c91-a262-16edb6b56338', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'صان الحجر', 'San El Hagar', 12, true),
                    ('fc84d1f3-9486-5ca4-9cc2-4bcbb0b6dd4f', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'الإبراهيمية', 'El Ibrahimiya', 13, true),
                    ('66b2a182-706b-5579-ad8e-2d79ba2aac26', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'مشتول السوق', 'Mashtool El Souk', 14, true),
                    ('211d38bd-fd60-5096-964a-b1c7771288e0', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'القرين', 'El Qurein', 15, true),
                    ('a8169c89-24b5-5bfc-a8b8-a25e63ae3e51', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'العاشر من رمضان', '10th of Ramadan', 16, true),
                    ('ea077eeb-c800-5131-ae2f-2457a754f1b8', '4bcc6c4a-c4b0-585a-a7be-ab176621944b', 'القنايات', 'El Qanayat', 17, true),
                    ('ff5a1584-76fc-5e87-a07d-5ddd43ff288b', '38d4d987-856d-5abd-b665-761605fce372', 'بني سويف', 'Beni Suef', 1, true),
                    ('06b37119-8951-5d90-8b66-628b594d93c9', '38d4d987-856d-5abd-b665-761605fce372', 'الواسطى', 'El Wasta', 2, true),
                    ('bfa46199-c089-55ee-9740-966b88b0fff1', '38d4d987-856d-5abd-b665-761605fce372', 'ناصر', 'Nasser', 3, true),
                    ('d051ebde-7012-540e-88ee-b4053875cb8c', '38d4d987-856d-5abd-b665-761605fce372', 'إهناسيا', 'Ihnasia', 4, true),
                    ('aa59cfb4-ee6d-5df3-b640-38c50ad9f9ae', '38d4d987-856d-5abd-b665-761605fce372', 'ببا', 'Biba', 5, true),
                    ('f2ac5f52-6ff8-5574-8048-b4873982f3f4', '38d4d987-856d-5abd-b665-761605fce372', 'الفشن', 'El Fashn', 6, true),
                    ('48c6a19a-c514-5da9-ab87-8a3da58ff1fc', '38d4d987-856d-5abd-b665-761605fce372', 'سمسطا', 'Sumusta', 7, true),
                    ('dde8e527-d0de-5c4b-b51a-def34945fab4', '8c32b8b5-e3fc-5f56-afe1-3d1a4034be90', 'الفيوم', 'Fayoum', 1, true),
                    ('682ebe64-7c7d-522a-a386-6be35742afbf', '8c32b8b5-e3fc-5f56-afe1-3d1a4034be90', 'سنورس', 'Sinnuris', 2, true),
                    ('c9318f4e-4950-5b57-98aa-b14007a0145e', '8c32b8b5-e3fc-5f56-afe1-3d1a4034be90', 'إطسا', 'Itsa', 3, true),
                    ('04370367-e5aa-5210-b9ea-655fe3b79357', '8c32b8b5-e3fc-5f56-afe1-3d1a4034be90', 'طامية', 'Tamiya', 4, true),
                    ('b581d62e-05fc-5a10-9679-f324a11682f7', '8c32b8b5-e3fc-5f56-afe1-3d1a4034be90', 'أبشواي', 'Abshway', 5, true),
                    ('c50277ab-f773-54f1-af0e-567c1fcfa57e', '8c32b8b5-e3fc-5f56-afe1-3d1a4034be90', 'يوسف الصديق', 'Youssef El Seddik', 6, true),
                    ('df437c8d-fdd2-5eb1-b50e-193818528623', '8c32b8b5-e3fc-5f56-afe1-3d1a4034be90', 'الفيوم الجديدة', 'New Fayoum', 7, true),
                    ('e02dd4ed-ca09-554f-a54b-13794d004dc2', '3e4c740c-2e8a-5c0b-a71b-1339972d12cc', 'المنيا', 'Minya', 1, true),
                    ('f4740386-ad40-5e42-af5f-c747fa96d8d2', '3e4c740c-2e8a-5c0b-a71b-1339972d12cc', 'ملوي', 'Mallawi', 2, true),
                    ('9b341fcb-0625-5087-984f-53958e191360', '3e4c740c-2e8a-5c0b-a71b-1339972d12cc', 'سمالوط', 'Samalout', 3, true),
                    ('6a80f0af-6fa5-5c50-8a9d-31157103a8d5', '3e4c740c-2e8a-5c0b-a71b-1339972d12cc', 'أبو قرقاص', 'Abu Qurqas', 4, true),
                    ('be71e49e-ecd5-521b-b892-8472e57d82cf', '3e4c740c-2e8a-5c0b-a71b-1339972d12cc', 'بني مزار', 'Beni Mazar', 5, true),
                    ('e75a0995-4a86-587b-8669-2c6a377b66e8', '3e4c740c-2e8a-5c0b-a71b-1339972d12cc', 'مطاي', 'Matai', 6, true),
                    ('d5e47cd0-1a3c-5a6c-9423-f41767884ab7', '3e4c740c-2e8a-5c0b-a71b-1339972d12cc', 'دير مواس', 'Deir Mawas', 7, true),
                    ('57e5f61a-a7b3-574b-bc86-b51066e5163b', '3e4c740c-2e8a-5c0b-a71b-1339972d12cc', 'العدوة', 'El Adwa', 8, true),
                    ('39cddc06-02a1-5e70-8efd-9ed33e2b903d', '3e4c740c-2e8a-5c0b-a71b-1339972d12cc', 'مغاغة', 'Maghagha', 9, true),
                    ('686370a1-7f72-5c9d-90a1-63dda8b38ffe', '3e4c740c-2e8a-5c0b-a71b-1339972d12cc', 'المنيا الجديدة', 'New Minya', 10, true),
                    ('867ad7da-b692-5c59-aadf-14166843dc0b', '0c29fffd-e0ba-50a2-a34a-5ac0a6562295', 'أسيوط', 'Asyut', 1, true),
                    ('57852052-8825-5ea9-9095-d067ea5e6a22', '0c29fffd-e0ba-50a2-a34a-5ac0a6562295', 'ديروط', 'Dairut', 2, true),
                    ('d5c159ad-1d6d-5169-a9ba-50711b77fdb8', '0c29fffd-e0ba-50a2-a34a-5ac0a6562295', 'القوصية', 'El Qusiya', 3, true),
                    ('f286135e-4eb3-550c-b317-be7b5e06ec5e', '0c29fffd-e0ba-50a2-a34a-5ac0a6562295', 'منفلوط', 'Manfalut', 4, true),
                    ('9186621e-300e-5406-bc31-0257a16aca2a', '0c29fffd-e0ba-50a2-a34a-5ac0a6562295', 'أبنوب', 'Abnoub', 5, true),
                    ('51053d09-2c1d-5677-9e11-e5a246ae2af2', '0c29fffd-e0ba-50a2-a34a-5ac0a6562295', 'أبو تيج', 'Abu Tig', 6, true),
                    ('17c602bc-d8ce-5f63-bdfc-59ac158d9155', '0c29fffd-e0ba-50a2-a34a-5ac0a6562295', 'الغنايم', 'El Ghanaim', 7, true),
                    ('b479a8f1-8356-58e6-ae46-d2642040e86e', '0c29fffd-e0ba-50a2-a34a-5ac0a6562295', 'ساحل سليم', 'Sahel Selim', 8, true),
                    ('810d9459-9a1c-5494-897d-287fdcb59a5c', '0c29fffd-e0ba-50a2-a34a-5ac0a6562295', 'البداري', 'El Badari', 9, true),
                    ('df3510da-9510-5680-95f5-3a2a6a794a84', '0c29fffd-e0ba-50a2-a34a-5ac0a6562295', 'الفتح', 'El Fath', 10, true),
                    ('fb3bb52d-8484-5793-a3c6-659f38017222', '0c29fffd-e0ba-50a2-a34a-5ac0a6562295', 'أسيوط الجديدة', 'New Asyut', 11, true),
                    ('3009e840-4e42-5fa8-966c-2e1c588e7aab', '5049355b-b04c-5584-b69d-f35b037b63a6', 'سوهاج', 'Sohag', 1, true),
                    ('e245022f-c4fe-5f7c-9a60-9d26bae72370', '5049355b-b04c-5584-b69d-f35b037b63a6', 'طهطا', 'Tahta', 2, true),
                    ('68171255-5bb8-5a7c-9685-ae8f2d478e50', '5049355b-b04c-5584-b69d-f35b037b63a6', 'جرجا', 'Girga', 3, true),
                    ('8e6bf042-bc69-51cf-a0ce-ac65664fc540', '5049355b-b04c-5584-b69d-f35b037b63a6', 'البلينا', 'El Balyana', 4, true),
                    ('40fe50a5-19cc-58ec-b574-8c6540ea87f1', '5049355b-b04c-5584-b69d-f35b037b63a6', 'المراغة', 'El Maragha', 5, true),
                    ('1bb3a71d-e21b-5ba2-8b2a-143912a63de2', '5049355b-b04c-5584-b69d-f35b037b63a6', 'أخميم', 'Akhmim', 6, true),
                    ('611ef718-6381-50fc-86cc-3251ac6c0551', '5049355b-b04c-5584-b69d-f35b037b63a6', 'ساقلته', 'Saqulta', 7, true),
                    ('865b7444-3311-5950-83df-3b915a836f88', '5049355b-b04c-5584-b69d-f35b037b63a6', 'جهينة', 'Guhayna', 8, true),
                    ('c33ba76b-e3e9-529e-8984-1c98b28ccc88', '5049355b-b04c-5584-b69d-f35b037b63a6', 'المنشأة', 'El Monshaa', 9, true),
                    ('e2e52f93-8281-5a4b-bd44-4e5e6998a525', '5049355b-b04c-5584-b69d-f35b037b63a6', 'دار السلام', 'Dar El Salam', 10, true),
                    ('9741f489-1407-5735-8de1-71d66c1eb39d', '5049355b-b04c-5584-b69d-f35b037b63a6', 'العسيرات', 'El Usayrat', 11, true),
                    ('0fc82870-5ed1-5090-8775-3a53287fa6c9', '5049355b-b04c-5584-b69d-f35b037b63a6', 'سوهاج الجديدة', 'New Sohag', 12, true),
                    ('75cf60e4-7bb1-5fbc-959b-4dd38b477b01', '3972ee2b-a791-5291-8f52-7511ef891b52', 'قنا', 'Qena', 1, true),
                    ('63bf77a0-b9b9-5979-b33e-37b36a72f777', '3972ee2b-a791-5291-8f52-7511ef891b52', 'نجع حمادي', 'Nag Hammadi', 2, true),
                    ('2b1dc418-bf4c-5aff-a2d7-3133a14005a5', '3972ee2b-a791-5291-8f52-7511ef891b52', 'دشنا', 'Deshna', 3, true),
                    ('6e5e1e3e-9499-53cc-b6cb-0862a14cdc6b', '3972ee2b-a791-5291-8f52-7511ef891b52', 'قفط', 'Qift', 4, true),
                    ('609f344c-6337-5a1c-a4d6-8bb1eb5d6ba9', '3972ee2b-a791-5291-8f52-7511ef891b52', 'أرمنت', 'Armant', 5, true),
                    ('b1d4cc59-043b-5bcc-a576-6102f7a1a316', '3972ee2b-a791-5291-8f52-7511ef891b52', 'الوقف', 'El Waqf', 6, true),
                    ('a126ead3-2f3a-5ef4-829c-cb19f958ea8d', '3972ee2b-a791-5291-8f52-7511ef891b52', 'أبو تشت', 'Abu Tesht', 7, true),
                    ('cb2278f4-f03f-536d-8205-381a3005f10d', '3972ee2b-a791-5291-8f52-7511ef891b52', 'فرشوط', 'Farshout', 8, true),
                    ('686d0979-ab72-59dc-8eea-41e33ba68be1', '3972ee2b-a791-5291-8f52-7511ef891b52', 'قنا الجديدة', 'New Qena', 9, true),
                    ('4f15d23f-5705-5113-a5d5-e0c1bc365ba2', 'db6b2790-49d0-56eb-82ee-01b2389d2653', 'أسوان', 'Aswan', 1, true),
                    ('250c80a7-e5f0-5f52-b0fc-e3f739b2586f', 'db6b2790-49d0-56eb-82ee-01b2389d2653', 'كوم أمبو', 'Kom Ombo', 2, true),
                    ('993f494d-493b-5298-8fc1-b510bf57f208', 'db6b2790-49d0-56eb-82ee-01b2389d2653', 'دراو', 'Daraw', 3, true),
                    ('64422ece-bced-5bee-afe6-51a5cf6ca1e4', 'db6b2790-49d0-56eb-82ee-01b2389d2653', 'إدفو', 'Edfu', 4, true),
                    ('6de51494-5858-5f4a-86ff-f79920ab12df', 'db6b2790-49d0-56eb-82ee-01b2389d2653', 'نصر النوبة', 'Nasr El Nuba', 5, true),
                    ('8040adc6-3c64-55ca-92c6-2390a0e85523', 'db6b2790-49d0-56eb-82ee-01b2389d2653', 'أبو سمبل', 'Abu Simbel', 6, true),
                    ('c580e86b-ca60-595e-98ee-ac06e35b7e66', 'db6b2790-49d0-56eb-82ee-01b2389d2653', 'السباعية', 'El Sebaiya', 7, true),
                    ('75287e29-7203-5de5-918b-76d418a1164f', 'db6b2790-49d0-56eb-82ee-01b2389d2653', 'كلابشة', 'Kalabsha', 8, true),
                    ('92aab47b-09a3-5ef2-94ff-8591934ea568', 'db6b2790-49d0-56eb-82ee-01b2389d2653', 'أسوان الجديدة', 'New Aswan', 9, true),
                    ('f0f409a1-cc0a-5837-84a6-d3f13e40a6bd', '60c6fe78-8a51-57c1-8b5f-70c86a1fe1ff', 'الأقصر', 'Luxor', 1, true),
                    ('b2b22f68-b222-5d60-88a4-b68d16ec0379', '60c6fe78-8a51-57c1-8b5f-70c86a1fe1ff', 'البياضية', 'El Bayadiya', 2, true),
                    ('2405a7c4-47a2-5feb-bef0-9ca82609ec7a', '60c6fe78-8a51-57c1-8b5f-70c86a1fe1ff', 'القرنة', 'El Qurna', 3, true),
                    ('db7f87c7-c614-5bda-99d6-47200cf13dc9', '60c6fe78-8a51-57c1-8b5f-70c86a1fe1ff', 'طيبة', 'Tiba', 4, true),
                    ('4ddae00e-0302-5da4-9f39-430f44b69c0c', '60c6fe78-8a51-57c1-8b5f-70c86a1fe1ff', 'الزينية', 'El Zainiya', 5, true),
                    ('0bde4117-499e-58a5-b059-f64298913fb0', '60c6fe78-8a51-57c1-8b5f-70c86a1fe1ff', 'إسنا', 'Esna', 6, true),
                    ('f67a261f-8e0d-527c-af9f-cef22fea088d', 'a012f2cf-639f-5ea6-a8b1-7e7e0af871b8', 'الغردقة', 'Hurghada', 1, true),
                    ('caa84e38-e855-5328-9cea-1af993df94ae', 'a012f2cf-639f-5ea6-a8b1-7e7e0af871b8', 'سفاجا', 'Safaga', 2, true),
                    ('8c4b66c0-2d45-5945-97a5-c498ce8eba35', 'a012f2cf-639f-5ea6-a8b1-7e7e0af871b8', 'القصير', 'El Quseir', 3, true),
                    ('e344b646-0243-5512-9d92-ca0de382eec0', 'a012f2cf-639f-5ea6-a8b1-7e7e0af871b8', 'مرسى علم', 'Marsa Alam', 4, true),
                    ('564bbbde-9d9b-5330-a932-e3f2a620cc19', 'a012f2cf-639f-5ea6-a8b1-7e7e0af871b8', 'رأس غارب', 'Ras Gharib', 5, true),
                    ('c54e87b2-a963-5b72-8cc6-13ac90e5ca65', 'a012f2cf-639f-5ea6-a8b1-7e7e0af871b8', 'حلايب', 'Halaib', 6, true),
                    ('9ebc9e35-3a47-50b2-9bc1-233d21bfd4af', 'a012f2cf-639f-5ea6-a8b1-7e7e0af871b8', 'الشلاتين', 'Shalateen', 7, true),
                    ('b34fbc93-8a0f-5d10-bc6b-fae34f725ce5', '73841d0e-da54-5db5-a7f8-e60b8aaaa547', 'الخارجة', 'El Kharga', 1, true),
                    ('8f403d39-5494-5183-a41e-e49ea5e40d8d', '73841d0e-da54-5db5-a7f8-e60b8aaaa547', 'الداخلة', 'El Dakhla', 2, true),
                    ('8976ceea-05e8-5e0d-aa8d-20039d750053', '73841d0e-da54-5db5-a7f8-e60b8aaaa547', 'الفرافرة', 'Farafra', 3, true),
                    ('3e3cf557-419d-5c75-8cde-55df2db99238', '73841d0e-da54-5db5-a7f8-e60b8aaaa547', 'باريس', 'Paris', 4, true),
                    ('084c86ab-d37d-5979-9e3b-1b45753d1e49', '73841d0e-da54-5db5-a7f8-e60b8aaaa547', 'بلاط', 'Balat', 5, true),
                    ('03e718de-730d-59df-ba4f-cf5e0a021816', '013d0b28-c4d1-5b24-81f7-23a039921347', 'مرسى مطروح', 'Marsa Matrouh', 1, true),
                    ('3133b958-5fe3-5de3-80d4-0634b4801473', '013d0b28-c4d1-5b24-81f7-23a039921347', 'الحمام', 'El Hammam', 2, true),
                    ('3a667d4c-dfe9-5001-af4a-e4594cb3d267', '013d0b28-c4d1-5b24-81f7-23a039921347', 'العلمين', 'El Alamein', 3, true),
                    ('115082ce-2678-55e1-b20c-8a7395901367', '013d0b28-c4d1-5b24-81f7-23a039921347', 'الضبعة', 'El Dabaa', 4, true),
                    ('ea305ba9-1481-5ac7-b78f-b7080336543f', '013d0b28-c4d1-5b24-81f7-23a039921347', 'سيدي براني', 'Sidi Barrani', 5, true),
                    ('f13826fc-ab15-59d6-8ee0-4febb9c03f92', '013d0b28-c4d1-5b24-81f7-23a039921347', 'السلوم', 'Sallum', 6, true),
                    ('f90bda43-7b95-54db-8f3f-3f973cbac7d2', '013d0b28-c4d1-5b24-81f7-23a039921347', 'النجيلة', 'El Negaila', 7, true),
                    ('26db50cf-61a3-5438-becb-40dd42021a69', '013d0b28-c4d1-5b24-81f7-23a039921347', 'سيوة', 'Siwa', 8, true),
                    ('fb1ea9cc-53b5-512b-84a5-4f40b8cc7388', '0e3608a2-6636-5515-a7c6-90a4234dc7a7', 'العريش', 'Arish', 1, true),
                    ('611a95d6-bc0d-59db-aa65-e7b77f29d251', '0e3608a2-6636-5515-a7c6-90a4234dc7a7', 'بئر العبد', 'Bir El Abd', 2, true),
                    ('b9e06f17-c31a-5f0f-8178-fb242dbe9a72', '0e3608a2-6636-5515-a7c6-90a4234dc7a7', 'الشيخ زويد', 'Sheikh Zuweid', 3, true),
                    ('d81d5f29-1bac-57a4-8b82-e9ccc1e6cd6a', '0e3608a2-6636-5515-a7c6-90a4234dc7a7', 'رفح', 'Rafah', 4, true),
                    ('cdb61dcf-a9f3-55d1-a1a0-8bde1e05958c', '0e3608a2-6636-5515-a7c6-90a4234dc7a7', 'نخل', 'Nakhl', 5, true),
                    ('64abfbac-be97-5122-87be-e872ac3e2c5e', '0e3608a2-6636-5515-a7c6-90a4234dc7a7', 'الحسنة', 'Hassana', 6, true),
                    ('15cf4752-6897-551e-983d-83f9fc3917fd', '8b7f95f9-fdaf-5934-a39b-1c6b3caa8c9e', 'شرم الشيخ', 'Sharm El Sheikh', 1, true),
                    ('f36dc465-2f59-5aaa-be50-5c447ed6b950', '8b7f95f9-fdaf-5934-a39b-1c6b3caa8c9e', 'طور سيناء', 'Tor Sinai', 2, true),
                    ('acdf9eeb-0aef-57da-b5ae-f561abfecd40', '8b7f95f9-fdaf-5934-a39b-1c6b3caa8c9e', 'دهب', 'Dahab', 3, true),
                    ('3c81e54c-c921-5a73-9370-da5b25cf0331', '8b7f95f9-fdaf-5934-a39b-1c6b3caa8c9e', 'نويبع', 'Nuweiba', 4, true),
                    ('956faa9d-c932-5b27-86e4-e1426137b2df', '8b7f95f9-fdaf-5934-a39b-1c6b3caa8c9e', 'سانت كاترين', 'Saint Catherine', 5, true),
                    ('d77f4815-ecb1-5eea-8b75-e60a5e3844aa', '8b7f95f9-fdaf-5934-a39b-1c6b3caa8c9e', 'أبو رديس', 'Abu Redis', 6, true),
                    ('4450a2f7-22ca-5b9a-adf7-bb4cc188b78c', '8b7f95f9-fdaf-5934-a39b-1c6b3caa8c9e', 'أبو زنيمة', 'Abu Zenima', 7, true),
                    ('61e5cb39-d7d3-51df-a401-af68fe66f81a', '8b7f95f9-fdaf-5934-a39b-1c6b3caa8c9e', 'رأس سدر', 'Ras Sedr', 8, true);
                """);

            // Clinics that already exist move onto the list without losing anything: their governorate comes from the
            // region text they carry and their city from the town they name, and the text columns stay as they are so
            // nothing that reads them changes. A town the list does not have yet is added under the clinic's own
            // governorate, so no clinic is left without a city.
            migrationBuilder.Sql(
                """
                UPDATE clinics c
                SET governorate_id = g.id
                FROM governorates g
                WHERE c.governorate_id IS NULL AND lower(g.name_en) = lower(c.region);

                UPDATE clinics c
                SET city_id = ci.id, governorate_id = ci.governorate_id
                FROM cities ci
                WHERE c.city_id IS NULL AND ci.governorate_id = c.governorate_id AND lower(ci.name_en) = lower(c.city);

                INSERT INTO cities (id, governorate_id, name_ar, name_en, sort_order, is_active)
                SELECT gen_random_uuid(), c.governorate_id, c.city, c.city, 900, true
                FROM clinics c
                WHERE c.governorate_id IS NOT NULL AND c.city_id IS NULL
                GROUP BY c.governorate_id, c.city;

                UPDATE clinics c
                SET city_id = ci.id
                FROM cities ci
                WHERE c.city_id IS NULL AND ci.governorate_id = c.governorate_id AND lower(ci.name_en) = lower(c.city);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_clinics_cities_city_id",
                table: "clinics");

            migrationBuilder.DropForeignKey(
                name: "fk_clinics_governorates_governorate_id",
                table: "clinics");

            migrationBuilder.DropTable(
                name: "cities");

            migrationBuilder.DropTable(
                name: "governorates");

            migrationBuilder.DropIndex(
                name: "ix_clinics_city_id",
                table: "clinics");

            migrationBuilder.DropIndex(
                name: "ix_clinics_governorate_id",
                table: "clinics");

            migrationBuilder.DropColumn(
                name: "city_id",
                table: "clinics");

            migrationBuilder.DropColumn(
                name: "governorate_id",
                table: "clinics");
        }
    }
}
